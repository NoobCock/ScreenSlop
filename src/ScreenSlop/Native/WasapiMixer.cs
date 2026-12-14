using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ScreenSlop;

// Persistent low-latency WASAPI shared-mode polyphonic mixer ("Pro Audio" MMCSS):
// - Streams an inaudible -114 dBFS (2e-6f) 2 Hz zero-DC pilot while SFX is enabled & user is active (<15 min idle),
//   preventing Intel SST (1s) / Realtek (5s) / NVIDIA HDMI (4s) / Nahimic / Sonar from powering down to D3 sleep
// - Wakes in ~0.2ms on hWakeEvent with ~6-12ms low-padding headroom for instant attack response even after hours of idle
// - Automatically follows default output endpoint switches & pauses cleanly when user walks away so Windows sleep works
internal static unsafe class WasapiMixer
{
    private const uint CLSCTX_ALL = 23;
    private const uint COINIT_MULTITHREADED = 0;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_NOPERSIST = 0x00080000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint UserAwayPauseMs = 15u * 60u * 1000u; // Pause D0 keep-alive after 15 min without mouse/keyboard input
    private const int MaxVoices = 16;
    private const float PilotAmp = 2.0e-6f; // -114 dBFS (~17 LSBs in 24-bit DMA, <0.07 LSB in 16-bit): 100% inaudible, defeats D3 zero-detect
    private const float Inv32768 = 1.0f / 32768.0f;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid SubFormatIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private struct VoiceSlot
    {
        public Sfx.PcmClip? Clip;
        public double Pos;
    }

    private static readonly object StartLock = new();
    private static readonly object PendingLock = new();
    private static readonly Sfx.PcmClip?[] PendingClips = new Sfx.PcmClip?[MaxVoices];
    private static int _pendingCount;

    private static Thread? _thread;
    private static IntPtr _wakeEvent;
    private static volatile bool _stopping;
    private static volatile bool _keepAliveWanted = true;
    private static volatile bool _deviceHealthy;
    private static Action? _periodicTouchCallback;

    public static bool IsHealthy => _deviceHealthy && !_stopping;

    public static void EnsureRunning(Action? periodicTouchCallback = null)
    {
        if (periodicTouchCallback != null)
            _periodicTouchCallback = periodicTouchCallback;
        if (_thread != null || _stopping)
            return;

        lock (StartLock)
        {
            if (_thread != null || _stopping)
                return;

            _wakeEvent = Win32.CreateEvent(IntPtr.Zero, false, false, null);
            _thread = new Thread(MixerThreadMain)
            {
                Name = "ScreenSlop.WasapiMixer",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _thread.Start();
        }
    }

    public static void SetKeepAliveWanted(bool wanted)
    {
        bool prev = _keepAliveWanted;
        _keepAliveWanted = wanted;
        if (wanted && !prev && _wakeEvent != IntPtr.Zero)
            Win32.SetEvent(_wakeEvent);
    }

    public static bool TryTrigger(Sfx.PcmClip clip)
    {
        if (_stopping) return false;
        EnsureRunning();
        if (_wakeEvent == IntPtr.Zero) return false;

        if (!clip.TryAddRef())
            return false;

        lock (PendingLock)
        {
            if (_pendingCount < MaxVoices)
            {
                PendingClips[_pendingCount++] = clip;
            }
            else
            {
                // Drop oldest pending trigger under extreme spam
                PendingClips[0]?.Release();
                Array.Copy(PendingClips, 1, PendingClips, 0, MaxVoices - 1);
                PendingClips[MaxVoices - 1] = clip;
            }
        }

        Win32.SetEvent(_wakeEvent);
        return true;
    }

    public static void Shutdown()
    {
        _stopping = true;
        _deviceHealthy = false;
        IntPtr ev = _wakeEvent;
        if (ev != IntPtr.Zero)
            Win32.SetEvent(ev);

        Thread? t = _thread;
        try { t?.Join(600); } catch { }

        lock (PendingLock)
        {
            for (int i = 0; i < _pendingCount; i++)
            {
                PendingClips[i]?.Release();
                PendingClips[i] = null;
            }
            _pendingCount = 0;
        }

        if (ev != IntPtr.Zero)
        {
            _wakeEvent = IntPtr.Zero;
            Win32.CloseHandle(ev);
        }
    }

    private static void MixerThreadMain()
    {
        Win32.CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        IntPtr hMmcss = IntPtr.Zero;
        try { hMmcss = Win32.AvSetMmThreadCharacteristicsW("Pro Audio", out _); } catch { }

        IntPtr pEnum = IntPtr.Zero;
        IntPtr pAudioClient = IntPtr.Zero;
        IntPtr pRenderClient = IntPtr.Zero;
        IntPtr hAudioEvent = Win32.CreateEvent(IntPtr.Zero, false, false, null);
        string currentDeviceId = "";
        uint mixRate = 48000;
        int mixChannels = 2;
        uint bufFrames = 0;
        uint idleTargetFrames = 0;
        bool clientStarted = false;

        var voices = new VoiceSlot[MaxVoices];
        int activeCount = 0;
        double pilotPhase = 0.0;
        uint lastEndpointCheckTick = Win32.GetTickCount();
        uint lastPageTouchTick = lastEndpointCheckTick;

        try
        {
            Guid clsidEnum = CLSID_MMDeviceEnumerator;
            Guid iidEnum = IID_IMMDeviceEnumerator;
            if (Win32.CoCreateInstance(ref clsidEnum, IntPtr.Zero, CLSCTX_ALL, ref iidEnum, out pEnum) < 0)
                pEnum = IntPtr.Zero;

            IntPtr* waitHandles = stackalloc IntPtr[2];

            while (!_stopping)
            {
                DrainPendingIntoVoices(voices, ref activeCount);

                uint nowTick = Win32.GetTickCount();
                bool userActive = Win32.GetUserIdleMilliseconds() < UserAwayPauseMs;
                bool shouldStream = activeCount > 0 || (_keepAliveWanted && userActive);

                // Periodically touch locked PCM pages (~every 3s) so OS working-set aging keeps hot PTEs
                if (unchecked(nowTick - lastPageTouchTick) >= 3000u)
                {
                    lastPageTouchTick = nowTick;
                    try { _periodicTouchCallback?.Invoke(); } catch { }
                }

                // Periodically check if default audio output endpoint changed (e.g. headphones/Bluetooth plugged in)
                if (pEnum != IntPtr.Zero && pAudioClient != IntPtr.Zero && unchecked(nowTick - lastEndpointCheckTick) >= 1500u)
                {
                    lastEndpointCheckTick = nowTick;
                    string latestId = QueryDefaultEndpointId(pEnum);
                    if (!string.IsNullOrEmpty(latestId) && !string.Equals(latestId, currentDeviceId, StringComparison.Ordinal))
                    {
                        TearDownClient(ref pAudioClient, ref pRenderClient, ref clientStarted);
                        currentDeviceId = "";
                    }
                }

                // Ensure WASAPI endpoint is open when we have audio or want D0 keep-alive
                if (pAudioClient == IntPtr.Zero && shouldStream && pEnum != IntPtr.Zero)
                {
                    if (TryOpenEndpoint(pEnum, hAudioEvent, out pAudioClient, out pRenderClient, out currentDeviceId,
                            out mixRate, out mixChannels, out bufFrames, out idleTargetFrames))
                    {
                        _deviceHealthy = true;
                        lastEndpointCheckTick = nowTick;
                    }
                    else
                    {
                        _deviceHealthy = false;
                        // Discard voices if no audio device exists so they don't pile up forever
                        ReleaseAllVoices(voices, ref activeCount);
                        Win32.WaitForSingleObject(_wakeEvent, 1500);
                        continue;
                    }
                }

                if (pAudioClient == IntPtr.Zero)
                {
                    _deviceHealthy = false;
                    Win32.WaitForSingleObject(_wakeEvent, 500);
                    continue;
                }

                // Pause stream cleanly when user walks away (>15 min) or both sounds are set to None
                if (!shouldStream)
                {
                    if (clientStarted)
                    {
                        AudioClientStop(pAudioClient);
                        AudioClientReset(pAudioClient);
                        clientStarted = false;
                    }
                    Win32.WaitForSingleObject(_wakeEvent, 400);
                    continue;
                }

                // Pre-prime & start stream if currently stopped
                if (!clientStarted)
                {
                    uint primeFrames = activeCount > 0 ? bufFrames : idleTargetFrames;
                    if (!RenderMixChunk(pRenderClient, primeFrames, mixRate, mixChannels, voices, ref activeCount, ref pilotPhase) ||
                        AudioClientStart(pAudioClient) < 0)
                    {
                        TearDownClient(ref pAudioClient, ref pRenderClient, ref clientStarted);
                        _deviceHealthy = false;
                        continue;
                    }
                    clientStarted = true;
                    _deviceHealthy = true;
                }

                // Mix immediately if new voices were triggered or buffer padding is below target
                if (AudioClientGetCurrentPadding(pAudioClient, out uint padding) < 0)
                {
                    TearDownClient(ref pAudioClient, ref pRenderClient, ref clientStarted);
                    _deviceHealthy = false;
                    continue;
                }

                DrainPendingIntoVoices(voices, ref activeCount);
                uint targetFrames = activeCount > 0 ? bufFrames : idleTargetFrames;
                if (padding < targetFrames)
                {
                    uint framesToWrite = targetFrames - padding;
                    if (!RenderMixChunk(pRenderClient, framesToWrite, mixRate, mixChannels, voices, ref activeCount, ref pilotPhase))
                    {
                        TearDownClient(ref pAudioClient, ref pRenderClient, ref clientStarted);
                        _deviceHealthy = false;
                        continue;
                    }
                }

                // Wait on EITHER WASAPI buffer period event OR instant hotkey wake event (~0.2ms wakeup!)
                waitHandles[0] = hAudioEvent;
                waitHandles[1] = _wakeEvent;
                Win32.WaitForMultipleObjects(2, waitHandles, false, 60);
            }
        }
        finally
        {
            _deviceHealthy = false;
            ReleaseAllVoices(voices, ref activeCount);
            TearDownClient(ref pAudioClient, ref pRenderClient, ref clientStarted);
            ComRelease(ref pEnum);
            if (hAudioEvent != IntPtr.Zero)
                Win32.CloseHandle(hAudioEvent);
            if (hMmcss != IntPtr.Zero)
                try { Win32.AvRevertMmThreadCharacteristics(hMmcss); } catch { }
            Win32.CoUninitialize();
        }
    }

    private static void DrainPendingIntoVoices(VoiceSlot[] voices, ref int activeCount)
    {
        lock (PendingLock)
        {
            if (_pendingCount == 0)
                return;

            for (int p = 0; p < _pendingCount; p++)
            {
                var clip = PendingClips[p];
                PendingClips[p] = null;
                if (clip == null) continue;

                if (activeCount < MaxVoices)
                {
                    voices[activeCount++] = new VoiceSlot { Clip = clip, Pos = 0.0 };
                }
                else
                {
                    // Steal voice closest to completion
                    int oldestIdx = 0;
                    double bestFrac = -1.0;
                    for (int i = 0; i < activeCount; i++)
                    {
                        var vc = voices[i].Clip;
                        double frac = vc != null && vc.Frames > 0 ? voices[i].Pos / vc.Frames : 2.0;
                        if (frac > bestFrac)
                        {
                            bestFrac = frac;
                            oldestIdx = i;
                        }
                    }
                    voices[oldestIdx].Clip?.Release();
                    voices[oldestIdx] = new VoiceSlot { Clip = clip, Pos = 0.0 };
                }
            }
            _pendingCount = 0;
        }
    }

    private static void ReleaseAllVoices(VoiceSlot[] voices, ref int activeCount)
    {
        for (int i = 0; i < activeCount; i++)
        {
            voices[i].Clip?.Release();
            voices[i] = default;
        }
        activeCount = 0;
    }

    private static bool RenderMixChunk(
        IntPtr pRenderClient, uint framesToWrite, uint mixRate, int mixCh,
        VoiceSlot[] voices, ref int activeCount, ref double pilotPhase)
    {
        if (framesToWrite == 0)
            return true;

        if (RenderClientGetBuffer(pRenderClient, framesToWrite, out IntPtr pData) < 0 || pData == IntPtr.Zero)
            return false;

        float* dst = (float*) pData;
        double pilotStep = (2.0 * Math.PI * 2.0) / Math.Max(8000u, mixRate);

        if (activeCount == 0)
        {
            // Fast keep-alive path: write -114 dBFS 2 Hz zero-DC sine pilot (prevents Audiodg & Intel SST/Realtek D3 sleep)
            for (uint f = 0; f < framesToWrite; f++)
            {
                float p = (float) Math.Sin(pilotPhase) * PilotAmp;
                pilotPhase += pilotStep;
                if (pilotPhase >= 6.283185307179586)
                    pilotPhase -= 6.283185307179586;

                float* row = dst + (long) f * mixCh;
                if (mixCh == 2)
                {
                    row[0] = p;
                    row[1] = -p;
                }
                else
                {
                    row[0] = p;
                    for (int c = 1; c < mixCh; c++)
                        row[c] = (c == 1) ? -p : 0.0f;
                }
            }
        }
        else
        {
            // Polyphonic mix path with 4-point Catmull-Rom cubic Hermite resampling + soft headroom limiter
            for (uint f = 0; f < framesToWrite; f++)
            {
                float p = (float) Math.Sin(pilotPhase) * PilotAmp;
                pilotPhase += pilotStep;
                if (pilotPhase >= 6.283185307179586)
                    pilotPhase -= 6.283185307179586;

                float sumL = p;
                float sumR = -p;

                for (int v = activeCount - 1; v >= 0; v--)
                {
                    var clip = voices[v].Clip;
                    if (clip == null || clip.Data == IntPtr.Zero || voices[v].Pos >= clip.Frames)
                    {
                        clip?.Release();
                        activeCount--;
                        if (v < activeCount)
                            voices[v] = voices[activeCount];
                        voices[activeCount] = default;
                        continue;
                    }

                    SampleClipCubic(clip, voices[v].Pos, out float sL, out float sR);
                    sumL += sL;
                    sumR += sR;
                    voices[v].Pos += (double) clip.SampleRate / mixRate;

                    if (voices[v].Pos >= clip.Frames)
                    {
                        clip.Release();
                        activeCount--;
                        if (v < activeCount)
                            voices[v] = voices[activeCount];
                        voices[activeCount] = default;
                    }
                }

                sumL = SoftLimit(sumL);
                sumR = SoftLimit(sumR);

                float* row = dst + (long) f * mixCh;
                if (mixCh == 2)
                {
                    row[0] = sumL;
                    row[1] = sumR;
                }
                else if (mixCh == 1)
                {
                    row[0] = SoftLimit((sumL + sumR) * 0.5f);
                }
                else
                {
                    row[0] = sumL;
                    row[1] = sumR;
                    for (int c = 2; c < mixCh; c++)
                        row[c] = 0.0f;
                }
            }
        }

        return RenderClientReleaseBuffer(pRenderClient, framesToWrite, 0) >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleClipCubic(Sfx.PcmClip clip, double pos, out float outL, out float outR)
    {
        int n = clip.Frames;
        int i1 = (int) pos;
        float t = (float) (pos - i1);
        int i0 = i1 > 0 ? i1 - 1 : 0;
        int i2 = i1 + 1 < n ? i1 + 1 : n - 1;
        int i3 = i1 + 2 < n ? i1 + 2 : n - 1;

        short* p = (short*) clip.Data;
        if (clip.Channels == 1)
        {
            float v = CubicHermite(p[i0] * Inv32768, p[i1] * Inv32768, p[i2] * Inv32768, p[i3] * Inv32768, t);
            outL = outR = v;
        }
        else
        {
            int o0 = i0 << 1, o1 = i1 << 1, o2 = i2 << 1, o3 = i3 << 1;
            outL = CubicHermite(p[o0] * Inv32768, p[o1] * Inv32768, p[o2] * Inv32768, p[o3] * Inv32768, t);
            outR = CubicHermite(p[o0 + 1] * Inv32768, p[o1 + 1] * Inv32768, p[o2 + 1] * Inv32768, p[o3 + 1] * Inv32768, t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float CubicHermite(float y0, float y1, float y2, float y3, float t)
    {
        float c0 = y1;
        float c1 = 0.5f * (y2 - y0);
        float c2 = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SoftLimit(float x)
    {
        if (x > 0.92f)
            return 0.92f + 0.08f * MathF.Tanh((x - 0.92f) * 12.5f);
        if (x < -0.92f)
            return -0.92f + 0.08f * MathF.Tanh((x + 0.92f) * 12.5f);
        return x;
    }

    private static bool TryOpenEndpoint(
        IntPtr pEnum, IntPtr hAudioEvent,
        out IntPtr pAudioClient, out IntPtr pRenderClient, out string deviceId,
        out uint mixRate, out int mixChannels, out uint bufFrames, out uint idleTargetFrames)
    {
        pAudioClient = IntPtr.Zero;
        pRenderClient = IntPtr.Zero;
        deviceId = "";
        mixRate = 48000;
        mixChannels = 2;
        bufFrames = 0;
        idleTargetFrames = 0;

        IntPtr pDevice = IntPtr.Zero;
        IntPtr pMixFmt = IntPtr.Zero;
        try
        {
            if (EnumGetDefaultAudioEndpoint(pEnum, 0, 0, out pDevice) < 0 || pDevice == IntPtr.Zero)
                return false;

            deviceId = ReadDeviceId(pDevice);

            Guid iidAc = IID_IAudioClient;
            if (DeviceActivate(pDevice, ref iidAc, CLSCTX_ALL, out pAudioClient) < 0 || pAudioClient == IntPtr.Zero)
                return false;

            if (AudioClientGetMixFormat(pAudioClient, out pMixFmt) < 0 || pMixFmt == IntPtr.Zero)
                return false;

            var extFmt = (Win32.WAVEFORMATEXTENSIBLE*) pMixFmt;
            uint rate = Math.Clamp(extFmt->Format.nSamplesPerSec, 8000u, 384000u);
            int ch = Math.Clamp((int) extFmt->Format.nChannels, 1, 16);

            bool nativeFloat32 = extFmt->Format.wBitsPerSample == 32 &&
                                 (extFmt->Format.wFormatTag == 3 ||
                                  (extFmt->Format.wFormatTag == 0xFFFE && extFmt->SubFormat == SubFormatIeeeFloat));

            if (AudioClientGetDevicePeriod(pAudioClient, out long defPeriodHns, out _) < 0 || defPeriodHns <= 0)
                defPeriodHns = 100_000; // 10ms default

            int hrInit;
            if (nativeFloat32)
            {
                hrInit = AudioClientInitialize(
                    pAudioClient, 0,
                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_NOPERSIST,
                    defPeriodHns, 0, pMixFmt);
                mixRate = rate;
                mixChannels = ch;
            }
            else
            {
                var fallbackFloat = new Win32.WAVEFORMATEX
                {
                    wFormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
                    nChannels = 2,
                    nSamplesPerSec = rate,
                    wBitsPerSample = 32,
                    nBlockAlign = 8,
                    nAvgBytesPerSec = rate * 8,
                    cbSize = 0
                };
                hrInit = AudioClientInitialize(
                    pAudioClient, 0,
                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_NOPERSIST |
                    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    defPeriodHns, 0, (IntPtr) (&fallbackFloat));
                mixRate = rate;
                mixChannels = 2;
            }

            if (hrInit < 0)
                return false;

            if (AudioClientSetEventHandle(pAudioClient, hAudioEvent) < 0)
                return false;

            if (AudioClientGetBufferSize(pAudioClient, out bufFrames) < 0 || bufFrames == 0)
                return false;

            Guid iidRc = IID_IAudioRenderClient;
            if (AudioClientGetService(pAudioClient, ref iidRc, out pRenderClient) < 0 || pRenderClient == IntPtr.Zero)
                return false;

            uint periodFrames = (uint) Math.Max(128L, (defPeriodHns * mixRate) / 10_000_000L);
            // Keep 1.35x engine period queued during idle keep-alive: zero underruns + ~6-10ms instant trigger headroom!
            idleTargetFrames = Math.Min(bufFrames, periodFrames + Math.Max(64u, periodFrames / 3u));
            return true;
        }
        catch
        {
            bool started = true;
            TearDownClient(ref pAudioClient, ref pRenderClient, ref started);
            return false;
        }
        finally
        {
            if (pMixFmt != IntPtr.Zero)
                Win32.CoTaskMemFree(pMixFmt);
            ComRelease(ref pDevice);
        }
    }

    private static string QueryDefaultEndpointId(IntPtr pEnum)
    {
        IntPtr pDev = IntPtr.Zero;
        try
        {
            if (EnumGetDefaultAudioEndpoint(pEnum, 0, 0, out pDev) < 0 || pDev == IntPtr.Zero)
                return "";
            return ReadDeviceId(pDev);
        }
        finally
        {
            ComRelease(ref pDev);
        }
    }

    private static string ReadDeviceId(IntPtr pDevice)
    {
        IntPtr pStr = IntPtr.Zero;
        try
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>) (*(IntPtr**) pDevice)[5];
            if (fn(pDevice, &pStr) >= 0 && pStr != IntPtr.Zero)
                return Marshal.PtrToStringUni(pStr) ?? "";
        }
        catch { }
        finally
        {
            if (pStr != IntPtr.Zero)
                Win32.CoTaskMemFree(pStr);
        }
        return "";
    }

    private static void TearDownClient(ref IntPtr pAudioClient, ref IntPtr pRenderClient, ref bool clientStarted)
    {
        if (clientStarted && pAudioClient != IntPtr.Zero)
        {
            try { AudioClientStop(pAudioClient); } catch { }
        }
        clientStarted = false;
        ComRelease(ref pRenderClient);
        ComRelease(ref pAudioClient);
    }

    private static void ComRelease(ref IntPtr pUnk)
    {
        IntPtr p = pUnk;
        if (p == IntPtr.Zero) return;
        pUnk = IntPtr.Zero;
        var rel = (delegate* unmanaged[Stdcall]<IntPtr, uint>) (*(IntPtr**) p)[2];
        rel(p);
    }

    private static int EnumGetDefaultAudioEndpoint(IntPtr pEnum, int dataFlow, int role, out IntPtr ppEndpoint)
    {
        IntPtr p = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>) (*(IntPtr**) pEnum)[4];
        int hr = fn(pEnum, dataFlow, role, &p);
        ppEndpoint = p;
        return hr;
    }

    private static int DeviceActivate(IntPtr pDev, ref Guid iid, uint clsCtx, out IntPtr ppInterface)
    {
        IntPtr p = IntPtr.Zero;
        fixed (Guid* pIid = &iid)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, IntPtr, IntPtr*, int>) (*(IntPtr**) pDev)[3];
            int hr = fn(pDev, pIid, clsCtx, IntPtr.Zero, &p);
            ppInterface = p;
            return hr;
        }
    }

    private static int AudioClientInitialize(IntPtr pAc, int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, long, long, IntPtr, IntPtr, int>) (*(IntPtr**) pAc)[3];
        return fn(pAc, shareMode, streamFlags, hnsBufferDuration, hnsPeriodicity, pFormat, IntPtr.Zero);
    }

    private static int AudioClientGetBufferSize(IntPtr pAc, out uint frames)
    {
        uint f = 0;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>) (*(IntPtr**) pAc)[4];
        int hr = fn(pAc, &f);
        frames = f;
        return hr;
    }

    private static int AudioClientGetCurrentPadding(IntPtr pAc, out uint padding)
    {
        uint p = 0;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>) (*(IntPtr**) pAc)[6];
        int hr = fn(pAc, &p);
        padding = p;
        return hr;
    }

    private static int AudioClientGetMixFormat(IntPtr pAc, out IntPtr ppFmt)
    {
        IntPtr p = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>) (*(IntPtr**) pAc)[8];
        int hr = fn(pAc, &p);
        ppFmt = p;
        return hr;
    }

    private static int AudioClientGetDevicePeriod(IntPtr pAc, out long defPeriod, out long minPeriod)
    {
        long d = 0, m = 0;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long*, long*, int>) (*(IntPtr**) pAc)[9];
        int hr = fn(pAc, &d, &m);
        defPeriod = d;
        minPeriod = m;
        return hr;
    }

    private static int AudioClientStart(IntPtr pAc)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int>) (*(IntPtr**) pAc)[10])(pAc);

    private static int AudioClientStop(IntPtr pAc)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int>) (*(IntPtr**) pAc)[11])(pAc);

    private static int AudioClientReset(IntPtr pAc)
        => ((delegate* unmanaged[Stdcall]<IntPtr, int>) (*(IntPtr**) pAc)[12])(pAc);

    private static int AudioClientSetEventHandle(IntPtr pAc, IntPtr hEv)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>) (*(IntPtr**) pAc)[13])(pAc, hEv);

    private static int AudioClientGetService(IntPtr pAc, ref Guid iid, out IntPtr ppv)
    {
        IntPtr p = IntPtr.Zero;
        fixed (Guid* pIid = &iid)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>) (*(IntPtr**) pAc)[14];
            int hr = fn(pAc, pIid, &p);
            ppv = p;
            return hr;
        }
    }

    private static int RenderClientGetBuffer(IntPtr pRc, uint numFrames, out IntPtr ppData)
    {
        IntPtr p = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>) (*(IntPtr**) pRc)[3];
        int hr = fn(pRc, numFrames, &p);
        ppData = p;
        return hr;
    }

    private static int RenderClientReleaseBuffer(IntPtr pRc, uint numFrames, uint flags)
        => ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>) (*(IntPtr**) pRc)[4])(pRc, numFrames, flags);
}
