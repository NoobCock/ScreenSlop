using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

// Lock-free-feeling resident SFX engine:
// - Preloads active shutter/done WAVs (embedded presets AND external PCM/32f WAVs) into unmanaged RAM (100% immune to .NET GC)
// - Warms winmm/wdmaud.drv once on a background thread at startup so hotkey #1 never eats a 360ms cold waveOutOpen stall
// - Dispatches all waveOut I/O on a dedicated AboveNormal background thread so screenshot capture & UI animations pay 0.00ms audio latency
public static unsafe class Sfx
{
    private sealed class PcmClip
    {
        public Win32.WAVEFORMATEX Fmt;
        public IntPtr Data;
        public uint Len;
        public DateTime LastWriteUtc;
    }

    private readonly record struct LiveVoice(IntPtr HWave, IntPtr Hdr);
    private readonly record struct Cmd(int Kind, string Spec, string[]? Keep); // 0=Play, 1=Preload, 2=Trim, 3=Stop

    private static readonly object QueueLock = new();
    private static readonly Queue<Cmd> Queue = new();
    private static readonly Dictionary<string, PcmClip> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<LiveVoice> Voices = new();
    private static readonly MediaPlayer[] ExtPlayers = [new(), new()];
    private static int _extSlot;
    private static string[]? _presets;
    private static Thread? _worker;
    private static volatile bool _stopping;
    private static bool _audioWarmed;
    private static volatile byte _touchSink;

    public static IReadOnlyList<string> Presets
    {
        get
        {
            if (_presets != null) return _presets;
            _presets = Assembly.GetExecutingAssembly()
                .GetManifestResourceNames()
                .Where(n => n.StartsWith("sfx:", StringComparison.OrdinalIgnoreCase))
                .Select(n => n.Substring(4))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return _presets;
        }
    }

    public static bool IsPreset(string spec)
        => !string.IsNullOrWhiteSpace(spec) &&
           spec.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) < 0 &&
           Presets.Contains(spec, StringComparer.OrdinalIgnoreCase);

    private static void EnsureWorker()
    {
        if (_worker != null || _stopping) return;
        lock (QueueLock)
        {
            if (_worker != null || _stopping) return;
            _worker = new Thread(WorkerLoop)
            {
                Name = "ScreenSlop.Sfx",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _worker.Start();
        }
    }

    public static void Preload(params string?[] specs)
    {
        if (_stopping) return;
        bool any = false;
        foreach (string? s in specs)
            if (!string.IsNullOrWhiteSpace(s)) { any = true; break; }
        if (!any) return;

        EnsureWorker();
        lock (QueueLock)
        {
            foreach (string? s in specs)
            {
                if (!string.IsNullOrWhiteSpace(s))
                    Queue.Enqueue(new Cmd(1, s.Trim(), null));
            }
            Monitor.Pulse(QueueLock);
        }
    }

    public static void TrimIdle(params string?[] keepSpecs)
    {
        if (_stopping || _worker == null) return;
        string[] keep = keepSpecs.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToArray();
        lock (QueueLock)
        {
            Queue.Enqueue(new Cmd(2, "", keep));
            Monitor.Pulse(QueueLock);
        }
    }

    public static void Play(string? spec)
    {
        if (_stopping || string.IsNullOrWhiteSpace(spec)) return;
        string trimmed = spec.Trim();

        if (!IsPreset(trimmed) && !trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            PlayExternalMediaPlayer(trimmed);
            return;
        }

        EnsureWorker();
        lock (QueueLock)
        {
            Queue.Enqueue(new Cmd(0, trimmed, null));
            Monitor.Pulse(QueueLock);
        }
    }

    private static void PlayExternalMediaPlayer(string spec)
    {
        if (!File.Exists(spec)) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var mp = ExtPlayers[_extSlot++ & 1];
                mp.Stop();
                mp.Open(new Uri(Path.GetFullPath(spec)));
                mp.Play();
            }
            catch { }
        });
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            Cmd cmd;
            bool hasCmd = false;

            lock (QueueLock)
            {
                if (Queue.Count == 0 && !_stopping)
                {
                    // Reap completed voices cleanly in background (250ms poll while voices play, infinite sleep when idle = 0% CPU)
                    int waitMs = Voices.Count > 0 ? 250 : Timeout.Infinite;
                    Monitor.Wait(QueueLock, waitMs);
                }

                if (Queue.Count > 0)
                {
                    cmd = Queue.Dequeue();
                    hasCmd = true;
                }
                else
                {
                    cmd = default;
                }
            }

            ReapFinished();

            if (!hasCmd)
            {
                if (_stopping) break;
                continue;
            }

            if (cmd.Kind == 3)
                break;

            try
            {
                switch (cmd.Kind)
                {
                    case 0:
                        PlayPcmOnWorker(cmd.Spec);
                        break;
                    case 1:
                        PreloadOnWorker(cmd.Spec);
                        break;
                    case 2:
                        TrimOnWorker(cmd.Keep ?? Array.Empty<string>());
                        break;
                }
            }
            catch { }
        }

        ReapFinished(forceAll: true);
        FreeAllClips();
    }

    private static void PreloadOnWorker(string spec)
    {
        var clip = EnsureClipLoaded(spec);
        if (clip != null)
        {
            TouchPages(clip);
            WarmAudioSubsystemOnce(clip.Fmt);
        }
    }

    private static void WarmAudioSubsystemOnce(Win32.WAVEFORMATEX fmt)
    {
        if (_audioWarmed) return;
        _audioWarmed = true;
        // One-time silent open/close off the UI thread forces wdmaud.drv + AudioSes.dll init at boot instead of 360ms on hotkey #1
        if (Win32.waveOutOpen(out IntPtr hw, Win32.WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) == 0 && hw != IntPtr.Zero)
            Win32.waveOutClose(hw);
    }

    private static void PlayPcmOnWorker(string spec)
    {
        var clip = EnsureClipLoaded(spec);
        if (clip == null)
        {
            // Fallback for exotic WAV encodings (ADPCM etc.)
            if (!IsPreset(spec))
                PlayExternalMediaPlayer(spec);
            return;
        }

        var fmt = clip.Fmt;
        if (Win32.waveOutOpen(out IntPtr hw, Win32.WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0 || hw == IntPtr.Zero)
            return;
        _audioWarmed = true;

        uint hdrSz = (uint) Marshal.SizeOf<Win32.WAVEHDR>();
        IntPtr hdrPtr = Marshal.AllocHGlobal((int) hdrSz);
        *(Win32.WAVEHDR*) hdrPtr = new Win32.WAVEHDR
        {
            lpData = clip.Data,
            dwBufferLength = clip.Len
        };

        if (Win32.waveOutPrepareHeader(hw, hdrPtr, hdrSz) != 0 ||
            Win32.waveOutWrite(hw, hdrPtr, hdrSz) != 0)
        {
            Win32.waveOutUnprepareHeader(hw, hdrPtr, hdrSz);
            Win32.waveOutClose(hw);
            Marshal.FreeHGlobal(hdrPtr);
            return;
        }

        Voices.Add(new LiveVoice(hw, hdrPtr));
    }

    private static PcmClip? EnsureClipLoaded(string spec)
    {
        bool preset = IsPreset(spec);
        if (Cache.TryGetValue(spec, out var hit))
        {
            if (preset) return hit;
            try
            {
                if (File.Exists(spec) && File.GetLastWriteTimeUtc(spec) == hit.LastWriteUtc)
                    return hit;
            }
            catch { return hit; }
            FreeClip(hit);
            Cache.Remove(spec);
        }

        PcmClip? clip = preset ? LoadEmbeddedWav(spec) : LoadExternalWav(spec);
        if (clip != null)
            Cache[spec] = clip;
        return clip;
    }

    private static void TrimOnWorker(string[] keep)
    {
        // Don't free a clip while an active voice is still reading its unmanaged PCM buffer!
        if (Voices.Count > 0) return;

        var keepSet = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
        var drop = new List<string>();
        foreach (var kv in Cache)
        {
            if (!keepSet.Contains(kv.Key))
                drop.Add(kv.Key);
            else
                TouchPages(kv.Value); // keep active shutter/done PCM pages warm in physical RAM
        }

        foreach (string k in drop)
        {
            FreeClip(Cache[k]);
            Cache.Remove(k);
        }
    }

    private static void TouchPages(PcmClip clip)
    {
        if (clip.Data == IntPtr.Zero || clip.Len == 0) return;
        byte* p = (byte*) clip.Data;
        byte acc = 0;
        for (uint off = 0; off < clip.Len; off += 4096)
            acc ^= p[off];
        acc ^= p[clip.Len - 1];
        _touchSink = acc;
    }

    private static void ReapFinished(bool forceAll = false)
    {
        uint hdrSz = (uint) Marshal.SizeOf<Win32.WAVEHDR>();
        for (int i = Voices.Count - 1; i >= 0; i--)
        {
            var v = Voices[i];
            var hdr = (Win32.WAVEHDR*) v.Hdr;
            if (!forceAll && (hdr->dwFlags & Win32.WHDR_DONE) == 0)
                continue;

            if (forceAll) Win32.waveOutReset(v.HWave);
            Win32.waveOutUnprepareHeader(v.HWave, v.Hdr, hdrSz);
            Win32.waveOutClose(v.HWave);
            Marshal.FreeHGlobal(v.Hdr);
            Voices.RemoveAt(i);
        }
    }

    private static void FreeClip(PcmClip c)
    {
        if (c.Data != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(c.Data);
            c.Data = IntPtr.Zero;
        }
    }

    private static void FreeAllClips()
    {
        foreach (var c in Cache.Values)
            FreeClip(c);
        Cache.Clear();
    }

    private static PcmClip? LoadEmbeddedWav(string name)
    {
        string? resName = Assembly.GetExecutingAssembly()
            .GetManifestResourceNames()
            .FirstOrDefault(r => r.Equals("sfx:" + name, StringComparison.OrdinalIgnoreCase));
        if (resName == null) return null;

        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName);
        if (s == null) return null;

        byte[] b = new byte[s.Length];
        int read = 0;
        while (read < b.Length)
        {
            int n = s.Read(b, read, b.Length - read);
            if (n <= 0) break;
            read += n;
        }
        return ParseWavBytes(b, default);
    }

    private static PcmClip? LoadExternalWav(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            if (fi.Length <= 44 || fi.Length > 16 * 1024 * 1024) return null; // cap resident external WAVs at 16MB
            return ParseWavBytes(File.ReadAllBytes(path), fi.LastWriteTimeUtc);
        }
        catch
        {
            return null;
        }
    }

    private static PcmClip? ParseWavBytes(byte[] b, DateTime mtime)
    {
        if (b.Length < 44) return null;
        if (Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE")
            return null;

        Win32.WAVEFORMATEX fmt = default;
        bool hasFmt = false;
        bool isFloat = false;
        int dataOff = -1, dataLen = 0;

        int pos = 12;
        while (pos + 8 <= b.Length)
        {
            string id = Encoding.ASCII.GetString(b, pos, 4);
            int sz = BitConverter.ToInt32(b, pos + 4);
            int body = pos + 8;
            if (sz < 0 || body + sz > b.Length) break;

            if (id == "fmt " && sz >= 16)
            {
                ushort tag = BitConverter.ToUInt16(b, body);
                ushort ch = BitConverter.ToUInt16(b, body + 2);
                uint rate = BitConverter.ToUInt32(b, body + 4);
                uint avg = BitConverter.ToUInt32(b, body + 8);
                ushort align = BitConverter.ToUInt16(b, body + 12);
                ushort bits = BitConverter.ToUInt16(b, body + 14);

                if (tag == 0xFFFE && sz >= 40)
                {
                    ushort subTag = BitConverter.ToUInt16(b, body + 24);
                    tag = subTag;
                }

                if (tag == 1 && bits is 8 or 16 or 24 or 32)
                {
                    fmt = new Win32.WAVEFORMATEX
                    {
                        wFormatTag = 1,
                        nChannels = ch,
                        nSamplesPerSec = rate,
                        nAvgBytesPerSec = avg,
                        nBlockAlign = align,
                        wBitsPerSample = bits,
                        cbSize = 0
                    };
                    hasFmt = true;
                }
                else if (tag == 3 && bits == 32)
                {
                    // Convert 32-bit IEEE float WAV (FL Studio exports etc.) straight into clean 16-bit PCM for instant waveOut playback
                    isFloat = true;
                    ushort outAlign = (ushort) (ch * 2);
                    fmt = new Win32.WAVEFORMATEX
                    {
                        wFormatTag = 1,
                        nChannels = ch,
                        nSamplesPerSec = rate,
                        nAvgBytesPerSec = rate * outAlign,
                        nBlockAlign = outAlign,
                        wBitsPerSample = 16,
                        cbSize = 0
                    };
                    hasFmt = true;
                }
            }
            else if (id == "data")
            {
                dataOff = body;
                dataLen = sz;
                if (hasFmt) break;
            }

            pos = body + sz + (sz & 1);
        }

        if (!hasFmt || dataOff < 0 || dataLen <= 0) return null;

        if (isFloat)
        {
            int samples = dataLen / 4;
            int outBytes = samples * 2;
            IntPtr ptr = Marshal.AllocHGlobal(outBytes);
            short* dst = (short*) ptr;
            fixed (byte* pSrc = b)
            {
                float* src = (float*) (pSrc + dataOff);
                for (int i = 0; i < samples; i++)
                    dst[i] = (short) Math.Clamp((int) MathF.Round(src[i] * 32767f), -32768, 32767);
            }
            return new PcmClip { Fmt = fmt, Data = ptr, Len = (uint) outBytes, LastWriteUtc = mtime };
        }
        else
        {
            IntPtr ptr = Marshal.AllocHGlobal(dataLen);
            Marshal.Copy(b, dataOff, ptr, dataLen);
            return new PcmClip { Fmt = fmt, Data = ptr, Len = (uint) dataLen, LastWriteUtc = mtime };
        }
    }

    public static void Shutdown()
    {
        _stopping = true;
        Thread? w;
        lock (QueueLock)
        {
            w = _worker;
            if (w != null)
            {
                Queue.Clear();
                Queue.Enqueue(new Cmd(3, "", null));
                Monitor.Pulse(QueueLock);
            }
        }
        try { w?.Join(800); } catch { }
    }
}
