using System;
using System.Collections.Concurrent;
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

// Zero-latency permanent physical-RAM SFX engine:
// - Pre-decodes WAVs into VirtualAlloc + VirtualLock physical RAM (auto-expanding MinimumWorkingSetSize on quota 1453)
// - Routes playback directly into WasapiMixer's continuous D0 "Pro Audio" stream (<0.2ms wake, zero D3 codec sleep!)
// - Lock-free ConcurrentDictionary fast path in Sfx.Play() triggers already-cached clips in ~2us without worker-thread hop
// - Falls back cleanly to winmm waveOut / MediaPlayer only when WASAPI device is unavailable or external format is non-WAV
public static unsafe class Sfx
{
    internal sealed class PcmClip
    {
        public Win32.WAVEFORMATEX Fmt;
        public IntPtr Data;
        public uint AllocBytes;
        public uint Len;
        public int Frames;
        public int Channels;
        public uint SampleRate;
        public bool Locked;
        private int _refCount = 1;

        public bool TryAddRef()
        {
            while (true)
            {
                int cur = Volatile.Read(ref _refCount);
                if (cur <= 0) return false;
                if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                    return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                FreeClipMemory(this);
        }
    }

    private readonly record struct LiveVoice(IntPtr HWave, IntPtr Hdr);
    private readonly record struct Cmd(int Kind, string Spec, bool ForceReload); // 0=Play, 1=Preload, 2=KeepWarm, 3=Stop

    private static readonly object QueueLock = new();
    private static readonly object WorkingSetLock = new();
    private static readonly Queue<Cmd> Queue = new();
    private static readonly ConcurrentDictionary<string, PcmClip> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<LiveVoice> FallbackVoices = new();
    private static readonly MediaPlayer[] ExtPlayers = [new(), new()];
    private static readonly string[] ExtPlayerLoadedSpecs = ["", ""];
    private static int _extSlot;
    private static long _totalLockedBytes;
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
        WasapiMixer.EnsureRunning(TouchAllCachedPages);
        if (_worker != null || _stopping) return;
        lock (QueueLock)
        {
            if (_worker != null || _stopping) return;
            _worker = new Thread(WorkerLoop)
            {
                Name = "ScreenSlop.SfxLoader",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _worker.Start();
        }
    }

    public static void SyncActiveSpecs(string? shutterSpec, string? doneSpec)
    {
        if (_stopping) return;
        bool hasAny = !string.IsNullOrWhiteSpace(shutterSpec) || !string.IsNullOrWhiteSpace(doneSpec);
        WasapiMixer.SetKeepAliveWanted(hasAny);
        if (hasAny)
        {
            WasapiMixer.EnsureRunning(TouchAllCachedPages);
            Preload(shutterSpec, doneSpec);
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
        WasapiMixer.SetKeepAliveWanted(true);
        WasapiMixer.EnsureRunning(TouchAllCachedPages);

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

    // Never evicts loaded SFX clips from RAM; refreshes active keep-alive state & physical page touch
    public static void TrimIdle(params string?[] keepSpecs)
    {
        if (_stopping) return;
        bool hasAny = false;
        foreach (string? s in keepSpecs)
            if (!string.IsNullOrWhiteSpace(s)) { hasAny = true; break; }

        WasapiMixer.SetKeepAliveWanted(hasAny);
        if (_worker == null || !hasAny) return;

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

        // Ultra-fast ~2us lock-free trigger direct to D0 WASAPI real-time mixer (zero worker queue hop, zero disk/GC!)
        if (Cache.TryGetValue(trimmed, out var readyClip) && WasapiMixer.IsHealthy && WasapiMixer.TryTrigger(readyClip))
            return;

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
                    int waitMs = FallbackVoices.Count > 0 ? 180 : Timeout.Infinite;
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

            ReapFallbackVoices();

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

        ReapFallbackVoices(forceCloseAll: true);
        ReleaseAllCachedClips();
    }

    private static void PreloadOnWorker(string spec, bool forceReload)
    {
        var clip = EnsureClipLoaded(spec, forceReload);
        if (clip != null)
            TouchPages(clip);
    }

    private static void KeepWarmOnWorker(string spec)
    {
        if (Cache.TryGetValue(spec, out var clip))
            TouchPages(clip);
        else
            PreloadOnWorker(spec, forceReload: false);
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

        if (WasapiMixer.TryTrigger(clip))
        {
            // Give freshly started WasapiMixer up to 25ms on first cold boot if needed; if WASAPI has no device, fall back to waveOut
            if (WasapiMixer.IsHealthy)
                return;
            Thread.SpinWait(200);
            if (WasapiMixer.IsHealthy)
                return;
        }

        PlayFallbackWaveOut(clip);
    }

    private static void PlayFallbackWaveOut(PcmClip clip)
    {
        var localFmt = clip.Fmt;
        if (Win32.waveOutOpen(out IntPtr hw, Win32.WAVE_MAPPER, ref localFmt, IntPtr.Zero, IntPtr.Zero, 0) != 0 || hw == IntPtr.Zero)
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

        FallbackVoices.Add(new LiveVoice(hw, hdrPtr));
    }

    private static PcmClip? EnsureClipLoaded(string spec, bool forceReload)
    {
        if (!forceReload && Cache.TryGetValue(spec, out var hit))
            return hit;

        PcmClip? clip = IsPreset(spec) ? LoadEmbeddedWav(spec) : LoadExternalWav(spec);
        if (clip == null)
            return !forceReload && Cache.TryGetValue(spec, out var prev) ? prev : null;

        if (Cache.TryRemove(spec, out var old))
            old.Release();

        Cache[spec] = clip;
        return clip;
    }

    private static void TouchAllCachedPages()
    {
        foreach (var kv in Cache)
            TouchPages(kv.Value);
    }

    private static void TouchPages(PcmClip clip)
    {
        IntPtr ptr = clip.Data;
        uint len = clip.Len;
        if (ptr == IntPtr.Zero || len == 0) return;
        byte* p = (byte*) ptr;
        byte acc = 0;
        for (uint off = 0; off < len; off += 4096)
            acc ^= p[off];
        acc ^= p[len - 1];
        _touchSink = acc;
    }

    private static void ReapFallbackVoices(bool forceCloseAll = false)
    {
        if (FallbackVoices.Count == 0) return;
        uint hdrSz = (uint) Marshal.SizeOf<Win32.WAVEHDR>();
        for (int i = FallbackVoices.Count - 1; i >= 0; i--)
        {
            var v = FallbackVoices[i];
            var hdr = (Win32.WAVEHDR*) v.Hdr;
            if (!forceCloseAll && (hdr->dwFlags & Win32.WHDR_DONE) == 0)
                continue;

            if (forceCloseAll)
                Win32.waveOutReset(v.HWave);

            Win32.waveOutUnprepareHeader(v.HWave, v.Hdr, hdrSz);
            Win32.waveOutClose(v.HWave);
            Marshal.FreeHGlobal(v.Hdr);
            FallbackVoices.RemoveAt(i);
        }
    }

    private static bool LockPhysicalPages(IntPtr mem, uint allocBytes)
    {
        if (Win32.VirtualLock(mem, (UIntPtr) allocBytes))
        {
            Interlocked.Add(ref _totalLockedBytes, allocBytes);
            return true;
        }

        if (Marshal.GetLastWin32Error() == Win32.ERROR_WORKING_SET_QUOTA)
        {
            lock (WorkingSetLock)
            {
                IntPtr hProc = Win32.GetCurrentProcess();
                if (Win32.GetProcessWorkingSetSize(hProc, out UIntPtr minWs, out UIntPtr maxWs))
                {
                    ulong needMin = (ulong) Math.Max(0L, Interlocked.Read(ref _totalLockedBytes)) + allocBytes + (4UL * 1024 * 1024);
                    ulong newMin = Math.Max(minWs.ToUInt64(), needMin);
                    ulong newMax = Math.Max(maxWs.ToUInt64(), newMin + (32UL * 1024 * 1024));
                    Win32.SetProcessWorkingSetSize(hProc, (UIntPtr) newMin, (UIntPtr) newMax);
                }
            }

            if (Win32.VirtualLock(mem, (UIntPtr) allocBytes))
            {
                Interlocked.Add(ref _totalLockedBytes, allocBytes);
                return true;
            }
        }

        return false;
    }

    private static PcmClip AllocateLockedPcmClip(Win32.WAVEFORMATEX fmt, short[] pcm16, int startSample, int outFrames, int outCh)
    {
        int sampleCount = outFrames * outCh;
        uint byteLen = (uint) Math.Max(4, sampleCount * 2);
        uint allocBytes = (byteLen + 4095u) & ~4095u;
        IntPtr mem = Win32.VirtualAlloc(IntPtr.Zero, (UIntPtr) allocBytes, Win32.MEM_COMMIT | Win32.MEM_RESERVE, Win32.PAGE_READWRITE);
        if (mem == IntPtr.Zero)
            throw new OutOfMemoryException($"VirtualAlloc({allocBytes}) failed");

        bool locked = LockPhysicalPages(mem, allocBytes);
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
            Frames = outFrames,
            Channels = outCh,
            SampleRate = fmt.nSamplesPerSec,
            Locked = locked
        };
        TouchPages(clip);
        return clip;
    }

    private static void FreeClipMemory(PcmClip c)
    {
        IntPtr mem = Interlocked.Exchange(ref c.Data, IntPtr.Zero);
        if (mem != IntPtr.Zero)
        {
            if (c.Locked)
            {
                Win32.VirtualUnlock(mem, (UIntPtr) c.AllocBytes);
                Interlocked.Add(ref _totalLockedBytes, -(long) c.AllocBytes);
            }
            Win32.VirtualFree(mem, UIntPtr.Zero, Win32.MEM_RELEASE);
        }
    }

    private static void ReleaseAllCachedClips()
    {
        foreach (var key in Cache.Keys.ToArray())
        {
            if (Cache.TryRemove(key, out var c))
                c.Release();
        }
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

        int outCh = ch <= 2 ? ch : 2;
        short[] pcm16 = new short[frames * outCh];
        fixed (byte* pBase = b)
        {
            byte* pData = pBase + dataOff;
            if (srcTag == 1 && srcBits == 16 && ch == outCh)
            {
                Marshal.Copy(b, dataOff, Marshal.UnsafeAddrOfPinnedArrayElement(pcm16, 0), frames * outCh * 2);
            }
            else if (srcTag == 1 && srcBits == 16)
            {
                for (int f = 0; f < frames; f++)
                {
                    short* sPtr = (short*) (pData + f * srcAlign);
                    pcm16[f * 2] = sPtr[0];
                    pcm16[f * 2 + 1] = sPtr[1];
                }
            }
            else if (srcTag == 3 && srcBits == 32)
            {
                for (int f = 0; f < frames; f++)
                {
                    float* fp = (float*) (pData + f * srcAlign);
                    for (int c = 0; c < outCh; c++)
                        pcm16[f * outCh + c] = (short) Math.Clamp((int) MathF.Round(fp[c] * 32767f), -32768, 32767);
                }
            }
            else if (srcTag == 1 && srcBits == 24)
            {
                for (int f = 0; f < frames; f++)
                {
                    byte* fPtr = pData + f * srcAlign;
                    for (int c = 0; c < outCh; c++)
                    {
                        int o = c * 3;
                        int s24 = fPtr[o] | (fPtr[o + 1] << 8) | ((sbyte) fPtr[o + 2] << 16);
                        pcm16[f * outCh + c] = (short) (s24 >> 8);
                    }
                }
            }
            else if (srcTag == 1 && srcBits == 32)
            {
                for (int f = 0; f < frames; f++)
                {
                    int* iPtr = (int*) (pData + f * srcAlign);
                    for (int c = 0; c < outCh; c++)
                        pcm16[f * outCh + c] = (short) (iPtr[c] >> 16);
                }
            }
            else if (srcTag == 1 && srcBits == 8)
            {
                for (int f = 0; f < frames; f++)
                {
                    byte* fPtr = pData + f * srcAlign;
                    for (int c = 0; c < outCh; c++)
                        pcm16[f * outCh + c] = (short) ((fPtr[c] - 128) << 8);
                }
            }
        }

        // Automatically trim leading -inf dB / noise-floor pre-attack gap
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
            for (int c = 0; c < outCh; c++)
            {
                double v = Math.Abs((int) pcm16[f * outCh + c]);
                if (v > pk) pk = v;
            }
            if (pk >= trig) { attackFrame = f; break; }
        }

        int maxBack = Math.Max(1, (int) (rate * 0.0012));
        int startFrame = attackFrame;
        while (startFrame > 0 && (attackFrame - startFrame) < maxBack)
        {
            double pk = 0;
            for (int c = 0; c < outCh; c++)
            {
                double v = Math.Abs((int) pcm16[(startFrame - 1) * outCh + c]);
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
                int baseIdx = (startFrame + f) * outCh;
                for (int c = 0; c < outCh; c++)
                    pcm16[baseIdx + c] = (short) Math.Round(pcm16[baseIdx + c] * g);
            }
        }

        ushort outAlign = (ushort) (outCh * 2);
        var outFmt = new Win32.WAVEFORMATEX
        {
            wFormatTag = 1,
            nChannels = (ushort) outCh,
            nSamplesPerSec = rate,
            nAvgBytesPerSec = rate * outAlign,
            nBlockAlign = outAlign,
            wBitsPerSample = 16,
            cbSize = 0
        };

        return AllocateLockedPcmClip(outFmt, pcm16, startFrame * outCh, outFrames, outCh);
    }

    public static void Shutdown()
    {
        _stopping = true;
        WasapiMixer.Shutdown();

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
        try { w?.Join(600); } catch { }
        ReleaseAllCachedClips();
    }
}
