using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ScreenSlop.Native;

internal readonly record struct HdrMonInfo(
	IntPtr HMon,
	string DeviceName,
	Win32.RECT Bounds,
	bool IsHdr,
	float SdrWhiteScRgb,
	float MaxNits);

internal static unsafe class HdrDisplay
{
	private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
	private const int ERROR_INSUFFICIENT_BUFFER = 122;
	private const int DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
	private const int DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
	private const int DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;
	private const int DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2 = 15;
	private enum AdvancedColorMode { Sdr = 0, Wcg = 1, Hdr = 2 }

	private const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
	private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
	private const int DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 = 12;
	private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int) 0x887A0027);
	private const int DXGI_ERROR_ACCESS_LOST = unchecked((int) 0x887A0026);
	private const uint D3D11_SDK_VERSION = 7;
	private const uint D3D11_USAGE_STAGING = 3;
	private const uint D3D11_CPU_ACCESS_READ = 0x20000;
	private const uint D3D11_MAP_READ = 1;

	private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
	private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
	private static readonly Guid IID_IDXGIOutput5 = new("80a07424-ab52-42eb-833c-0c42fd282d98");
	private static readonly Guid IID_IDXGIOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1");
	private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

	private sealed class DuplSlot : IDisposable
	{
		public IntPtr Device;
		public IntPtr Context;
		public IntPtr Dupl;
		public IntPtr Staging;
		public int TexW, TexH;
		public uint TexFmt;
		public int Rotation;
		public int DeskW, DeskH;
		public float MaxNits;
		public bool HasCachedFrame;
		public bool HwCursorVisible;

		public void Dispose()
		{
			Win32.ComRelease(ref Staging);
			Win32.ComRelease(ref Dupl);
			Win32.ComRelease(ref Context);
			Win32.ComRelease(ref Device);
			HasCachedFrame = false;
			HwCursorVisible = false;
		}
	}

	private static readonly object DuplLock = new();
	private static readonly Dictionary<string, DuplSlot> Slots = new(StringComparer.OrdinalIgnoreCase);

	private static ReadOnlySpan<DISPLAYCONFIG_PATH_INFO> ActivePaths()
	{
		// A display mode switch can change the path count between the two calls.
		for (int attempt = 0; attempt < 3; attempt++)
		{
			if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
				break;

			var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
			var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
			int rc = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
			if (rc == 0) return paths.AsSpan(0, (int) pathCount);
			if (rc != ERROR_INSUFFICIENT_BUFFER) break;
		}
		return [];
	}

	private static bool IsHdrActive(DISPLAYCONFIG_PATH_TARGET_INFO target)
	{
		var info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2
		{
			header = new()
			{
				type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2,
				size = (uint) sizeof(DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2),
				adapterId = target.adapterId,
				id = target.id
			}
		};
		if (DisplayConfigGetDeviceInfo(&info) == 0)
			return info.activeColorMode == AdvancedColorMode.Hdr;

		var legacy = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
		{
			header = new()
			{
				type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
				size = (uint) sizeof(DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO),
				adapterId = target.adapterId,
				id = target.id
			}
		};
		const uint enabled = 0x2, wideColor = 0x4, forceDisabled = 0x8;
		return DisplayConfigGetDeviceInfo(&legacy) == 0
			&& (legacy.value & (enabled | wideColor | forceDisabled)) == enabled;
	}

	public static bool AnyHdrActive()
	{
		foreach (ref readonly var path in ActivePaths())
			if (IsHdrActive(path.targetInfo)) return true;
		return false;
	}

	public static List<HdrMonInfo> QueryMonitors()
	{
		var hdrWhites = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
		foreach (ref readonly var path in ActivePaths())
		{
			var target = path.targetInfo;
			if (!IsHdrActive(target)) continue;

			var name = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
			{
				header = new()
				{
					type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
					size = (uint) sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME),
					adapterId = path.sourceInfo.adapterId,
					id = path.sourceInfo.id
				}
			};
			if (DisplayConfigGetDeviceInfo(&name) != 0 || name.viewGdiDeviceName[0] == 0) continue;

			var white = new DISPLAYCONFIG_SDR_WHITE_LEVEL
			{
				header = new()
				{
					type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
					size = (uint) sizeof(DISPLAYCONFIG_SDR_WHITE_LEVEL),
					adapterId = target.adapterId,
					id = target.id
				}
			};
			float level = DisplayConfigGetDeviceInfo(&white) == 0 && white.SDRWhiteLevel > 0
				? Math.Clamp(white.SDRWhiteLevel / 1000.0f, 1.0f, 8.0f)
				: 1.0f;
			hdrWhites.TryAdd(new string(name.viewGdiDeviceName, 0, 32).TrimEnd('\0'), level);
		}

		var list = new List<HdrMonInfo>(4);
		Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Win32.RECT _, IntPtr _) =>
		{
			var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
			if (GetMonitorInfoW(hMon, ref mi))
			{
				string dev = mi.szDevice ?? "";
				bool hdr = hdrWhites.TryGetValue(dev, out float white);
				list.Add(new HdrMonInfo(hMon, dev, mi.rcMonitor, hdr, hdr ? white : 1.0f, 1000.0f));
			}
			return true;
		}, IntPtr.Zero);
		return list;
	}

	public static void InvalidateCache()
	{
		lock (DuplLock)
		{
			foreach (var s in Slots.Values)
				s.Dispose();
			Slots.Clear();
		}
	}

	public static void TrimIdle() => InvalidateCache();

	// Captures monitor region (subX, subY, subW, subH in monitor-local desktop coords) into dstFp16 (8 bytes/px, R16G16B16A16_FLOAT).
	// cursorBaked is true when DWM software-composited the mouse pointer directly into the desktop texture (DXGI PointerPosition.Visible == 0).
	public static bool TryCaptureMonitorFp16(
		string deviceName,
		int subX, int subY, int subW, int subH,
		byte* dstFp16, int dstStride,
		out float maxNits,
		out bool cursorBaked)
	{
		maxNits = 1000.0f;
		cursorBaked = false;
		if (string.IsNullOrEmpty(deviceName) || subW <= 0 || subH <= 0 || dstFp16 == null)
			return false;

		lock (DuplLock)
		{
			for (int attempt = 0; attempt < 2; attempt++)
			{
				if (!Slots.TryGetValue(deviceName, out var slot))
				{
					slot = CreateDuplSlot(deviceName);
					if (slot == null) return false;
					Slots[deviceName] = slot;
				}

				int hr = AcquireIntoStaging(slot);
				if (hr >= 0 && CopyStagingSubRectToFp16(slot, subX, subY, subW, subH, dstFp16, dstStride))
				{
					maxNits = slot.MaxNits > 80.0f ? slot.MaxNits : 1000.0f;
					cursorBaked = !slot.HwCursorVisible;
					return true;
				}

				slot.Dispose();
				Slots.Remove(deviceName);
				if (hr != DXGI_ERROR_ACCESS_LOST) return false;
			}
			return false;
		}
	}

	private static DuplSlot? CreateDuplSlot(string targetDevice)
	{
		IntPtr factory = IntPtr.Zero;
		Guid iidFactory = IID_IDXGIFactory1;
		if (CreateDXGIFactory1(ref iidFactory, out factory) < 0 || factory == IntPtr.Zero)
			return null;

		try
		{
			for (uint aIdx = 0; ; aIdx++)
			{
				IntPtr adapter = IntPtr.Zero;
				int hrA = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>) (*(IntPtr**) factory)[12])(factory, aIdx, &adapter);
				if (hrA < 0 || adapter == IntPtr.Zero)
					break;

				try
				{
					for (uint oIdx = 0; ; oIdx++)
					{
						IntPtr output = IntPtr.Zero;
						int hrO = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>) (*(IntPtr**) adapter)[7])(adapter, oIdx, &output);
						if (hrO < 0 || output == IntPtr.Zero)
							break;

						try
						{
							DXGI_OUTPUT_DESC desc = default;
							if (((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>) (*(IntPtr**) output)[7])(output, &desc) < 0)
								continue;

							string dev = new string(desc.DeviceName).TrimEnd('\0');
							if (!dev.Equals(targetDevice, StringComparison.OrdinalIgnoreCase))
								continue;

							float maxNits = 1000.0f;
							IntPtr out6 = IntPtr.Zero;
							Guid iid6 = IID_IDXGIOutput6;
							if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>) (*(IntPtr**) output)[0])(output, &iid6, &out6) >= 0 && out6 != IntPtr.Zero)
							{
								try
								{
									DXGI_OUTPUT_DESC1 d1 = default;
									if (((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC1*, int>) (*(IntPtr**) out6)[27])(out6, &d1) >= 0)
									{
										if (d1.MaxLuminance >= 100.0f && d1.MaxLuminance <= 10000.0f)
											maxNits = d1.MaxLuminance;
										else if (d1.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020)
											maxNits = 1000.0f;
									}
								}
								finally
								{
									Win32.ComRelease(ref out6);
								}
							}

							uint* levels = stackalloc uint[2] { 0xb100, 0xb000 }; // 11.1, 11.0
							IntPtr device = IntPtr.Zero, context = IntPtr.Zero;
							uint chosenLevel = 0;
							int hrDev = D3D11CreateDevice(adapter, 0 /* UNKNOWN */, IntPtr.Zero, 0x20 /* BGRA_SUPPORT */, levels, 2, D3D11_SDK_VERSION, out device, out chosenLevel, out context);
							if (hrDev < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
							{
								Win32.ComRelease(ref context);
								Win32.ComRelease(ref device);
								return null;
							}

							IntPtr dupl = IntPtr.Zero;
							IntPtr out5 = IntPtr.Zero;
							Guid iid5 = IID_IDXGIOutput5;
							if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>) (*(IntPtr**) output)[0])(output, &iid5, &out5) >= 0 && out5 != IntPtr.Zero)
							{
								try
								{
									uint* fmts = stackalloc uint[2] { DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_B8G8R8A8_UNORM };
									((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint*, IntPtr*, int>) (*(IntPtr**) out5)[26])(out5, device, 0, 2, fmts, &dupl);
								}
								finally
								{
									Win32.ComRelease(ref out5);
								}
							}

							if (dupl == IntPtr.Zero)
							{
								IntPtr out1 = IntPtr.Zero;
								Guid iid1 = IID_IDXGIOutput1;
								if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>) (*(IntPtr**) output)[0])(output, &iid1, &out1) >= 0 && out1 != IntPtr.Zero)
								{
									try
									{
										((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>) (*(IntPtr**) out1)[22])(out1, device, &dupl);
									}
									finally
									{
										Win32.ComRelease(ref out1);
									}
								}
							}

							if (dupl == IntPtr.Zero)
							{
								Win32.ComRelease(ref context);
								Win32.ComRelease(ref device);
								return null;
							}

							return new DuplSlot
							{
								Device = device,
								Context = context,
								Dupl = dupl,
								Rotation = desc.Rotation,
								DeskW = Math.Max(1, desc.DesktopCoordinates.W),
								DeskH = Math.Max(1, desc.DesktopCoordinates.H),
								MaxNits = maxNits
							};
						}
						finally
						{
							Win32.ComRelease(ref output);
						}
					}
				}
				finally
				{
					Win32.ComRelease(ref adapter);
				}
			}
		}
		finally
		{
			Win32.ComRelease(ref factory);
		}
		return null;
	}

	private static int AcquireIntoStaging(DuplSlot slot)
	{
		bool wasWarm = slot.HasCachedFrame;
		if (!wasWarm)
		{
			long deadline = Environment.TickCount64 + 160;
			while (!slot.HasCachedFrame)
			{
				long remaining = deadline - Environment.TickCount64;
				if (remaining <= 0) return DXGI_ERROR_WAIT_TIMEOUT;
				int hr = AcquireOnce(slot, (uint) remaining, out _);
				if (hr < 0) return hr;
			}
		}

		// Drain any queued pointer-only or desktop updates so Staging holds the freshest frame.
		bool gotFreshDesktop = !wasWarm;
		for (int i = 0; i < 16; i++)
		{
			int hr = AcquireOnce(slot, 0, out bool updated);
			if (hr == DXGI_ERROR_WAIT_TIMEOUT) break;
			if (hr < 0) return hr;
			if (updated) gotFreshDesktop = true;
		}

		if (!gotFreshDesktop)
		{
			int hr = AcquireOnce(slot, 8, out bool updated);
			if (hr < 0 && hr != DXGI_ERROR_WAIT_TIMEOUT) return hr;
			if (updated)
			{
				int tail = AcquireOnce(slot, 0, out _);
				if (tail < 0 && tail != DXGI_ERROR_WAIT_TIMEOUT) return tail;
			}
		}

		return 0;
	}

	private static int AcquireOnce(DuplSlot slot, uint timeoutMs, out bool updatedDesktop)
	{
		updatedDesktop = false;
		DXGI_OUTDUPL_FRAME_INFO info = default;
		IntPtr desktopRes = IntPtr.Zero;
		int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>) (*(IntPtr**) slot.Dupl)[8])(slot.Dupl, timeoutMs, &info, &desktopRes);
		if (hr < 0)
			return hr;

		try
		{
			if (info.LastMouseUpdateTime != 0)
				slot.HwCursorVisible = info.PointerPosition.Visible != 0;

			// A new duplicator can report just the pointer before it has any desktop pixels.
			if (info.LastPresentTime == 0 || info.AccumulatedFrames == 0)
				return 0;
			if (desktopRes == IntPtr.Zero) return -1;

			IntPtr tex = IntPtr.Zero;
			Guid iidTex = IID_ID3D11Texture2D;
			if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>) (*(IntPtr**) desktopRes)[0])(desktopRes, &iidTex, &tex) < 0 || tex == IntPtr.Zero)
				return -1;

			try
			{
				D3D11_TEXTURE2D_DESC desc = default;
				((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>) (*(IntPtr**) tex)[10])(tex, &desc);

				if (desc.Format != DXGI_FORMAT_R16G16B16A16_FLOAT)
					return -1;

				if (slot.Staging == IntPtr.Zero || slot.TexW != (int) desc.Width || slot.TexH != (int) desc.Height || slot.TexFmt != desc.Format)
				{
					Win32.ComRelease(ref slot.Staging);
					var sDesc = new D3D11_TEXTURE2D_DESC
					{
						Width = desc.Width,
						Height = desc.Height,
						MipLevels = 1,
						ArraySize = 1,
						Format = desc.Format,
						SampleCount = 1,
						SampleQuality = 0,
						Usage = D3D11_USAGE_STAGING,
						BindFlags = 0,
						CPUAccessFlags = D3D11_CPU_ACCESS_READ,
						MiscFlags = 0
					};
					IntPtr staging = IntPtr.Zero;
					int hrS = ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>) (*(IntPtr**) slot.Device)[5])(slot.Device, &sDesc, IntPtr.Zero, &staging);
					if (hrS < 0 || staging == IntPtr.Zero)
						return hrS;

					slot.Staging = staging;
					slot.TexW = (int) desc.Width;
					slot.TexH = (int) desc.Height;
					slot.TexFmt = desc.Format;
				}

				((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>) (*(IntPtr**) slot.Context)[47])(slot.Context, slot.Staging, tex);
				slot.HasCachedFrame = true;
				updatedDesktop = true;
				return 0;
			}
			finally
			{
				Win32.ComRelease(ref tex);
			}
		}
		finally
		{
			Win32.ComRelease(ref desktopRes);
			((delegate* unmanaged[Stdcall]<IntPtr, int>) (*(IntPtr**) slot.Dupl)[14])(slot.Dupl);
		}
	}

	private static bool CopyStagingSubRectToFp16(DuplSlot slot, int subX, int subY, int subW, int subH, byte* dstFp16, int dstStride)
	{
		if (slot.Staging == IntPtr.Zero || slot.TexFmt != DXGI_FORMAT_R16G16B16A16_FLOAT)
			return false;

		D3D11_MAPPED_SUBRESOURCE mapped = default;
		int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>) (*(IntPtr**) slot.Context)[14])(slot.Context, slot.Staging, 0, D3D11_MAP_READ, 0, &mapped);
		if (hr < 0 || mapped.pData == IntPtr.Zero)
			return false;

		try
		{
			byte* srcBase = (byte*) mapped.pData;
			int srcPitch = (int) mapped.RowPitch;
			int tw = slot.TexW, th = slot.TexH;
			int rot = slot.Rotation;

			if (rot is 0 or 1 && subX >= 0 && subY >= 0 && subX + subW <= tw && subY + subH <= th)
			{
				int rowBytes = subW * 8;
				for (int y = 0; y < subH; y++)
				{
					byte* s = srcBase + (long) (subY + y) * srcPitch + (long) subX * 8;
					byte* d = dstFp16 + (long) y * dstStride;
					Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
				}
				return true;
			}

			for (int y = 0; y < subH; y++)
			{
				int dy = subY + y;
				ulong* dRow = (ulong*) (dstFp16 + (long) y * dstStride);
				for (int x = 0; x < subW; x++)
				{
					int dx = subX + x;
					int sx, sy;
					switch (rot)
					{
						case 2: sx = dy; sy = th - 1 - dx; break;
						case 3: sx = tw - 1 - dx; sy = th - 1 - dy; break;
						case 4: sx = tw - 1 - dy; sy = dx; break;
						default: sx = dx; sy = dy; break;
					}
					sx = Math.Clamp(sx, 0, tw - 1);
					sy = Math.Clamp(sy, 0, th - 1);
					dRow[x] = *(ulong*) (srcBase + (long) sy * srcPitch + (long) sx * 8);
				}
			}
			return true;
		}
		finally
		{
			((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>) (*(IntPtr**) slot.Context)[15])(slot.Context, slot.Staging, 0);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct LUID { public uint LowPart; public int HighPart; }

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_RATIONAL { public uint Numerator, Denominator; }

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_PATH_SOURCE_INFO
	{
		public LUID adapterId;
		public uint id, modeInfoIdx, statusFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_PATH_TARGET_INFO
	{
		public LUID adapterId;
		public uint id, modeInfoIdx, outputTechnology, rotation, scaling;
		public DISPLAYCONFIG_RATIONAL refreshRate;
		public uint scanLineOrdering;
		public int targetAvailable;
		public uint statusFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_PATH_INFO
	{
		public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
		public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
		public uint flags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_MODE_INFO
	{
		public uint infoType, id;
		public LUID adapterId;
		private fixed byte _union[48];
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
	{
		public int type;
		public uint size;
		public LUID adapterId;
		public uint id;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
	{
		public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
		public fixed char viewGdiDeviceName[32];
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
	{
		public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
		public uint value;
		public int colorEncoding;
		public uint bitsPerColorChannel;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2
	{
		public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
		public uint value;
		public int colorEncoding;
		public uint bitsPerColorChannel;
		public AdvancedColorMode activeColorMode;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DISPLAYCONFIG_SDR_WHITE_LEVEL
	{
		public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
		public uint SDRWhiteLevel;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct MONITORINFOEXW
	{
		public int cbSize;
		public Win32.RECT rcMonitor;
		public Win32.RECT rcWork;
		public uint dwFlags;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string szDevice;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DXGI_OUTPUT_DESC
	{
		public fixed char DeviceName[32];
		public Win32.RECT DesktopCoordinates;
		public int AttachedToDesktop;
		public int Rotation;
		public IntPtr Monitor;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DXGI_OUTPUT_DESC1
	{
		public fixed char DeviceName[32];
		public Win32.RECT DesktopCoordinates;
		public int AttachedToDesktop;
		public int Rotation;
		public IntPtr Monitor;
		public uint BitsPerColor;
		public int ColorSpace;
		public fixed float RedPrimary[2];
		public fixed float GreenPrimary[2];
		public fixed float BluePrimary[2];
		public fixed float WhitePoint[2];
		public float MinLuminance;
		public float MaxLuminance;
		public float MaxFullFrameLuminance;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DXGI_OUTDUPL_POINTER_POSITION
	{
		public Win32.POINT Position;
		public int Visible;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DXGI_OUTDUPL_FRAME_INFO
	{
		public long LastPresentTime;
		public long LastMouseUpdateTime;
		public uint AccumulatedFrames;
		public int RectsCoalesced;
		public int ProtectedContentMaskedOut;
		public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
		public uint TotalMetadataBufferSize;
		public uint PointerShapeBufferSize;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11_TEXTURE2D_DESC
	{
		public uint Width, Height, MipLevels, ArraySize, Format;
		public uint SampleCount, SampleQuality;
		public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11_MAPPED_SUBRESOURCE
	{
		public IntPtr pData;
		public uint RowPitch;
		public uint DepthPitch;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

	[DllImport("user32.dll")]
	private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

	[DllImport("user32.dll")]
	private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

	[DllImport("user32.dll")]
	private static extern int DisplayConfigGetDeviceInfo(void* requestPacket);

	[DllImport("dxgi.dll")]
	private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

	[DllImport("d3d11.dll")]
	private static extern int D3D11CreateDevice(
		IntPtr pAdapter, uint driverType, IntPtr software, uint flags,
		uint* pFeatureLevels, uint featureLevels, uint sdkVersion,
		out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);
}
