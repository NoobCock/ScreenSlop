using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace ScreenSlop;

public static class Sfx
{
    private sealed class PcmClip
    {
        public Win32.WAVEFORMATEX Fmt;
        public IntPtr Data;
        public uint Len;
    }

    private readonly record struct LiveVoice(IntPtr HWave, IntPtr Hdr);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, PcmClip> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<LiveVoice> Voices = new();
    private static readonly MediaPlayer[] ExtPlayers = [new(), new()];
    private static int _extSlot;
    private static string[]? _presets;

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

    public static void Play(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;

        if (IsPreset(spec))
        {
            PlayEmbedded(spec);
            return;
        }

        if (!File.Exists(spec)) return;

        // external file (.wav / 32f FL exports / .mp3 / .flac / .m4a) via 2-voice rotating MediaPlayer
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

    private static unsafe void PlayEmbedded(string name)
    {
        lock (Gate)
        {
            ReapFinished();

            if (!Cache.TryGetValue(name, out var clip))
            {
                clip = LoadEmbeddedWav(name);
                if (clip == null) return;
                Cache[name] = clip;
            }

            var fmt = clip.Fmt;
            if (Win32.waveOutOpen(out IntPtr hw, Win32.WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0 || hw == IntPtr.Zero)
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

            Voices.Add(new LiveVoice(hw, hdrPtr));
        }
    }

    private static unsafe void ReapFinished(bool forceAll = false)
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
        if (b.Length < 44) return null;
        if (Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE")
            return null;

        Win32.WAVEFORMATEX fmt = default;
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
                fmt = new Win32.WAVEFORMATEX
                {
                    wFormatTag = BitConverter.ToUInt16(b, body),
                    nChannels = BitConverter.ToUInt16(b, body + 2),
                    nSamplesPerSec = BitConverter.ToUInt32(b, body + 4),
                    nAvgBytesPerSec = BitConverter.ToUInt32(b, body + 8),
                    nBlockAlign = BitConverter.ToUInt16(b, body + 12),
                    wBitsPerSample = BitConverter.ToUInt16(b, body + 14),
                    cbSize = 0
                };
                hasFmt = true;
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

        // unmanaged buffer so GC never relocates PCM samples under winmm's nose
        IntPtr ptr = Marshal.AllocHGlobal(dataLen);
        Marshal.Copy(b, dataOff, ptr, dataLen);
        return new PcmClip { Fmt = fmt, Data = ptr, Len = (uint) dataLen };
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            ReapFinished(forceAll: true);
            foreach (var c in Cache.Values)
            {
                if (c.Data != IntPtr.Zero)
                    Marshal.FreeHGlobal(c.Data);
            }
            Cache.Clear();
        }
    }
}
