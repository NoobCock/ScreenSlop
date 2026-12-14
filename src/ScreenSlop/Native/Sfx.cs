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

// Permanent physical-RAM resident SFX engine:
// - Pre-decodes WAVs (embedded presets + external PCM/float WAVs) into VirtualAlloc + VirtualLock pages (never GC'd, never paged out, never evicted)
// - Automatically trims leading -inf dB / noise-floor pre-attack gaps so sample #0 is the true attack
// - Pools pre-opened standby HWAVEOUT handles so hotkey capture triggers waveOutWrite in <0.1ms with zero cold WASAPI RPC or disk I/O
public static unsafe class Sfx
{
    private sealed class PcmClip
    {
        public Win32.WAVEFORMATEX Fmt;
        public IntPtr Data;
        public uint AllocBytes;
        public uint Len;
        public bool Locked;
    }

    private readonly record struct LiveVoice(IntPtr HWave, IntPtr Hdr, Win32.WAVEFORMATEX Fmt);
    private readonly record struct StandbyHandle(IntPtr HWave, Win32.WAVEFORMATEX Fmt);
    private readonly record struct Cmd(int Kind, string Spec, bool ForceReload); // 0=Play, 1=Preload, 2=KeepWarm, 3=Stop

    private const int MaxStandbyVoices = 2;

    private static readonly object QueueLock = new();
    private static readonly Queue<Cmd> Queue = new();
    private static readonly Dictionary<string, PcmClip> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<LiveVoice> Voices = new();
    private static readonly List<StandbyHandle> Standby = new(MaxStandbyVoices);
    private static readonly MediaPlayer[] ExtPlayers = [new(), new()];
    private static readonly string[] ExtPlayerLoadedSpecs = ["", ""];
    private static int _extSlot;
    private static string[]? _presets;
    private static Thread? _worker;
    private static volatile bool _stopping;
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
                {
                    string trimmed = s.Trim();
                    if (!IsPreset(trimmed) && !trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                        PreloadExternalMediaPlayer(trimmed);
                    else
                        Queue.Enqueue(new Cmd(1, trimmed, ForceReload: false));
                }
            }
            Monitor.Pulse(QueueLock);
        }
    }

    public static void ReloadAndPlayExternal(string? spec)
    {
        if (_stopping || string.IsNullOrWhiteSpace(spec)) return;
        string trimmed = spec.Trim();
        if (!IsPreset(trimmed) && !trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            PlayExternalMediaPlayer(trimmed, forceReload: true);
            return;
        }

        EnsureWorker();
        lock (QueueLock)
        {
            Queue.Enqueue(new Cmd(1, trimmed, ForceReload: true));
            Queue.Enqueue(new Cmd(0, trimmed, ForceReload: false));
            Monitor.Pulse(QueueLock);
        }
    }

    // Never evicts loaded SFX clips from RAM; only refreshes physical page touch & standby audio handle
    public static void TrimIdle(params string?[] keepSpecs)
    {
        if (_stopping || _worker == null) return;
        lock (QueueLock)
        {
            foreach (string? s in keepSpecs)
                if (!string.IsNullOrWhiteSpace(s))
                    Queue.Enqueue(new Cmd(2, s.Trim(), ForceReload: false));
            Monitor.Pulse(QueueLock);
        }
    }

    public static void Play(string? spec)
    {
        if (_stopping || string.IsNullOrWhiteSpace(spec)) return;
        string trimmed = spec.Trim();

        if (!IsPreset(trimmed) && !trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            PlayExternalMediaPlayer(trimmed, forceReload: false);
            return;
        }

        EnsureWorker();
        lock (QueueLock)
        {
            Queue.Enqueue(new Cmd(0, trimmed, ForceReload: false));
            Monitor.Pulse(QueueLock);
        }
    }

    private static void PreloadExternalMediaPlayer(string spec)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                string full = Path.GetFullPath(spec);
                if (!File.Exists(full)) return;
                for (int i = 0; i < ExtPlayerLoadedSpecs.Length; i++)
                    if (string.Equals(ExtPlayerLoadedSpecs[i], full, StringComparison.OrdinalIgnoreCase))
                        return;
                int slot = _extSlot++ & 1;
                ExtPlayers[slot].Open(new Uri(full));
                ExtPlayerLoadedSpecs[slot] = full;
            }
            catch { }
        });
    }

    private static void PlayExternalMediaPlayer(string spec, bool forceReload)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                string full = Path.GetFullPath(spec);
                if (!forceReload)
                {
                    for (int i = 0; i < ExtPlayerLoadedSpecs.Length; i++)
                    {
                        if (string.Equals(ExtPlayerLoadedSpecs[i], full, StringComparison.OrdinalIgnoreCase))
                        {
                            var cachedMp = ExtPlayers[i];
                            cachedMp.Position = TimeSpan.Zero;
                            cachedMp.Play();
                            return;
                        }
                    }
                }
                if (!File.Exists(full)) return;
                int slot = _extSlot++ & 1;
                var mp = ExtPlayers[slot];
                mp.Stop();
                mp.Open(new Uri(full));
                ExtPlayerLoadedSpecs[slot] = full;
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
                    int waitMs = Voices.Count > 0 ? 180 : Timeout.Infinite;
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
                        PreloadOnWorker(cmd.Spec, cmd.ForceReload);
                        break;
                    case 2:
                        KeepWarmOnWorker(cmd.Spec);
                        break;
                }
            }
            catch { }
        }

        ReapFinished(forceCloseAll: true);
        CloseAllStandby();
        FreeAllClips();
    }

    private static void PreloadOnWorker(string spec, bool forceReload)
    {
        var clip = EnsureClipLoaded(spec, forceReload);
        if (clip != null)
        {
            TouchPages(clip);
            EnsureStandbyVoice(clip.Fmt);
        }
    }

    private static void KeepWarmOnWorker(string spec)
    {
        if (Cache.TryGetValue(spec, out var clip))
        {
            TouchPages(clip);
            EnsureStandbyVoice(clip.Fmt);
        }
        else
        {
            PreloadOnWorker(spec, forceReload: false);
        }
    }

    private static bool FormatsEqual(in Win32.WAVEFORMATEX a, in Win32.WAVEFORMATEX b)
        => a.wFormatTag == b.wFormatTag &&
           a.nChannels == b.nChannels &&
           a.nSamplesPerSec == b.nSamplesPerSec &&
           a.wBitsPerSample == b.wBitsPerSample &&
           a.nBlockAlign == b.nBlockAlign;

    private static void EnsureStandbyVoice(Win32.WAVEFORMATEX fmt)
    {
        for (int i = 0; i < Standby.Count; i++)
            if (FormatsEqual(Standby[i].Fmt, fmt))
                return;

        if (Standby.Count >= MaxStandbyVoices)
        {
            Win32.waveOutClose(Standby[0].HWave);
            Standby.RemoveAt(0);
        }

        var localFmt = fmt;
        if (Win32.waveOutOpen(out IntPtr hw, Win32.WAVE_MAPPER, ref localFmt, IntPtr.Zero, IntPtr.Zero, 0) == 0 && hw != IntPtr.Zero)
            Standby.Add(new StandbyHandle(hw, fmt));
    }

    private static IntPtr AcquireVoice(Win32.WAVEFORMATEX fmt)
    {
        for (int i = Standby.Count - 1; i >= 0; i--)
        {
            if (FormatsEqual(Standby[i].Fmt, fmt))
            {
                IntPtr ready = Standby[i].HWave;
                Standby.RemoveAt(i);
                return ready;
            }
        }

        var localFmt = fmt;
        return Win32.waveOutOpen(out IntPtr hw, Win32.WAVE_MAPPER, ref localFmt, IntPtr.Zero, IntPtr.Zero, 0) == 0
            ? hw
            : IntPtr.Zero;
    }

    private static void PlayPcmOnWorker(string spec)
    {
        var clip = EnsureClipLoaded(spec, forceReload: false);
        if (clip == null)
        {
            if (!IsPreset(spec))
                PlayExternalMediaPlayer(spec, forceReload: false);
            return;
        }

        IntPtr hw = AcquireVoice(clip.Fmt);
        if (hw == IntPtr.Zero)
            return;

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

        Voices.Add(new LiveVoice(hw, hdrPtr, clip.Fmt));

        // Replenish a warm standby handle AFTER firing waveOutWrite so rapid-fire consecutive hotkeys also hit 0ms standby!
        EnsureStandbyVoice(clip.Fmt);
    }

    private static PcmClip? EnsureClipLoaded(string spec, bool forceReload)
    {
        // Zero disk stat syscalls on cache hit! Clips stay locked in physical RAM permanently unless explicitly reloaded in Settings.
        if (Cache.TryGetValue(spec, out var hit))
        {
            if (!forceReload)
                return hit;
            FreeClip(hit);
            Cache.Remove(spec);
        }

        PcmClip? clip = IsPreset(spec) ? LoadEmbeddedWav(spec) : LoadExternalWav(spec);
        if (clip != null)
            Cache[spec] = clip;
        return clip;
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

    private static void ReapFinished(bool forceCloseAll = false)
    {
        uint hdrSz = (uint) Marshal.SizeOf<Win32.WAVEHDR>();
        for (int i = Voices.Count - 1; i >= 0; i--)
        {
            var v = Voices[i];
            var hdr = (Win32.WAVEHDR*) v.Hdr;
            if (!forceCloseAll && (hdr->dwFlags & Win32.WHDR_DONE) == 0)
                continue;

            if (forceCloseAll)
                Win32.waveOutReset(v.HWave);

            Win32.waveOutUnprepareHeader(v.HWave, v.Hdr, hdrSz);
            Marshal.FreeHGlobal(v.Hdr);
            Voices.RemoveAt(i);

            // Recycle finished voice into warm standby pool instead of tearing down WASAPI endpoint!
            bool keepStandby = !forceCloseAll && Standby.Count < MaxStandbyVoices;
            if (keepStandby)
            {
                for (int s = 0; s < Standby.Count; s++)
                {
                    if (FormatsEqual(Standby[s].Fmt, v.Fmt))
                    {
                        keepStandby = false;
                        break;
                    }
                }
            }

            if (keepStandby)
                Standby.Add(new StandbyHandle(v.HWave, v.Fmt));
            else
                Win32.waveOutClose(v.HWave);
        }
    }

    private static void CloseAllStandby()
    {
        foreach (var s in Standby)
            if (s.HWave != IntPtr.Zero)
                Win32.waveOutClose(s.HWave);
        Standby.Clear();
    }

    private static PcmClip AllocateLockedPcmClip(Win32.WAVEFORMATEX fmt, short[] pcm16, int startSample, int sampleCount)
    {
        uint byteLen = (uint) Math.Max(4, sampleCount * 2);
        uint allocBytes = (byteLen + 4095u) & ~4095u;
        IntPtr mem = Win32.VirtualAlloc(IntPtr.Zero, (UIntPtr) allocBytes, Win32.MEM_COMMIT | Win32.MEM_RESERVE, Win32.PAGE_READWRITE);
        if (mem == IntPtr.Zero)
            throw new OutOfMemoryException($"VirtualAlloc({allocBytes}) failed");

        bool locked = Win32.VirtualLock(mem, (UIntPtr) allocBytes);
        fixed (short* pSrc = pcm16)
        {
            Buffer.MemoryCopy(pSrc + startSample, (void*) mem, allocBytes, sampleCount * 2L);
        }

        var clip = new PcmClip
        {
            Fmt = fmt,
            Data = mem,
            AllocBytes = allocBytes,
            Len = byteLen,
            Locked = locked
        };
        TouchPages(clip);
        return clip;
    }

    private static void FreeClip(PcmClip c)
    {
        if (c.Data != IntPtr.Zero)
        {
            if (c.Locked)
                Win32.VirtualUnlock(c.Data, (UIntPtr) c.AllocBytes);
            Win32.VirtualFree(c.Data, UIntPtr.Zero, Win32.MEM_RELEASE);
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
        return ParseWavBytes(b);
    }

    private static PcmClip? LoadExternalWav(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            if (fi.Length <= 44 || fi.Length > 16 * 1024 * 1024) return null;
            return ParseWavBytes(File.ReadAllBytes(path));
        }
        catch
        {
            return null;
        }
    }

    private static PcmClip? ParseWavBytes(byte[] b)
    {
        if (b.Length < 44) return null;
        if (Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE")
            return null;

        ushort srcTag = 0, ch = 0, srcAlign = 0, srcBits = 0;
        uint rate = 0;
        bool hasFmt = false;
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
                ch = BitConverter.ToUInt16(b, body + 2);
                rate = BitConverter.ToUInt32(b, body + 4);
                srcAlign = BitConverter.ToUInt16(b, body + 12);
                srcBits = BitConverter.ToUInt16(b, body + 14);
                if (tag == 0xFFFE && sz >= 40)
                    tag = BitConverter.ToUInt16(b, body + 24);

                if ((tag == 1 && srcBits is 8 or 16 or 24 or 32) || (tag == 3 && srcBits == 32))
                {
                    srcTag = tag;
                    hasFmt = ch is >= 1 and <= 8 && rate >= 4000 && srcAlign > 0;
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

        int frames = dataLen / srcAlign;
        if (frames <= 0) return null;

        // Normalize all PCM/Float WAVs into clean 16-bit PCM so leading pre-attack silence can be trimmed uniformly
        short[] pcm16 = new short[frames * ch];
        fixed (byte* pBase = b)
        {
            byte* pData = pBase + dataOff;
            if (srcTag == 1 && srcBits == 16)
            {
                Marshal.Copy(b, dataOff, Marshal.UnsafeAddrOfPinnedArrayElement(pcm16, 0), frames * ch * 2);
            }
            else if (srcTag == 3 && srcBits == 32)
            {
                float* fp = (float*) pData;
                int total = frames * ch;
                for (int i = 0; i < total; i++)
                    pcm16[i] = (short) Math.Clamp((int) MathF.Round(fp[i] * 32767f), -32768, 32767);
            }
            else if (srcTag == 1 && srcBits == 24)
            {
                for (int f = 0; f < frames; f++)
                {
                    byte* fPtr = pData + f * srcAlign;
                    for (int c = 0; c < ch; c++)
                    {
                        int o = c * 3;
                        int s24 = fPtr[o] | (fPtr[o + 1] << 8) | ((sbyte) fPtr[o + 2] << 16);
                        pcm16[f * ch + c] = (short) (s24 >> 8);
                    }
                }
            }
            else if (srcTag == 1 && srcBits == 32)
            {
                for (int f = 0; f < frames; f++)
                {
                    int* iPtr = (int*) (pData + f * srcAlign);
                    for (int c = 0; c < ch; c++)
                        pcm16[f * ch + c] = (short) (iPtr[c] >> 16);
                }
            }
            else if (srcTag == 1 && srcBits == 8)
            {
                for (int f = 0; f < frames; f++)
                {
                    byte* fPtr = pData + f * srcAlign;
                    for (int c = 0; c < ch; c++)
                        pcm16[f * ch + c] = (short) ((fPtr[c] - 128) << 8);
                }
            }
        }

        // Automatically trim any leading -inf dB / noise-floor pre-attack dead gap (even on user-supplied custom WAVs!)
        double globalPeak = 1.0;
        for (int i = 0; i < pcm16.Length; i++)
        {
            double a = Math.Abs((int) pcm16[i]);
            if (a > globalPeak) globalPeak = a;
        }

        double trig = Math.Max(184.0, globalPeak * 0.018);
        int attackFrame = 0;
        for (int f = 0; f < frames; f++)
        {
            double pk = 0;
            for (int c = 0; c < ch; c++)
            {
                double v = Math.Abs((int) pcm16[f * ch + c]);
                if (v > pk) pk = v;
            }
            if (pk >= trig) { attackFrame = f; break; }
        }

        int maxBack = Math.Max(1, (int) (rate * 0.0012));
        int startFrame = attackFrame;
        while (startFrame > 0 && (attackFrame - startFrame) < maxBack)
        {
            double pk = 0;
            for (int c = 0; c < ch; c++)
            {
                double v = Math.Abs((int) pcm16[(startFrame - 1) * ch + c]);
                if (v > pk) pk = v;
            }
            if (pk <= 33.0) break;
            startFrame--;
        }

        int outFrames = Math.Max(1, frames - startFrame);
        if (startFrame > 0)
        {
            int rampIn = Math.Min(12, outFrames);
            for (int f = 0; f < rampIn; f++)
            {
                double g = (f + 1) / (double) (rampIn + 1);
                int baseIdx = (startFrame + f) * ch;
                for (int c = 0; c < ch; c++)
                    pcm16[baseIdx + c] = (short) Math.Round(pcm16[baseIdx + c] * g);
            }
        }

        ushort outAlign = (ushort) (ch * 2);
        var outFmt = new Win32.WAVEFORMATEX
        {
            wFormatTag = 1,
            nChannels = ch,
            nSamplesPerSec = rate,
            nAvgBytesPerSec = rate * outAlign,
            nBlockAlign = outAlign,
            wBitsPerSample = 16,
            cbSize = 0
        };

        return AllocateLockedPcmClip(outFmt, pcm16, startFrame * ch, outFrames * ch);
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
                Queue.Enqueue(new Cmd(3, "", false));
                Monitor.Pulse(QueueLock);
            }
        }
        try { w?.Join(800); } catch { }
    }
}
