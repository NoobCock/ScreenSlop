using System;
using System.Threading;

using ScreenSlop.Capture;
using ScreenSlop.Native;

namespace ScreenSlop;

internal static class Program
{
	public static int WakeMsg;
	public static int SetupExitMsg;
	public static string[] CmdArgs = Array.Empty<string>();
	private static Mutex? _mtx;

	[STAThread]
	public static void Main(string[] args)
	{
		CmdArgs = args;
		WakeMsg = Win32.RegisterWindowMessage("ScreenSlop_WakeUp");
		SetupExitMsg = Win32.RegisterWindowMessage("ScreenSlop_ExitForSetup");
		_mtx = new Mutex(true, @"Local\ScreenSlop_Mtx", out bool fresh);
		if (!fresh)
		{
			Win32.PostMessage(Win32.HWND_BROADCAST, WakeMsg, IntPtr.Zero, IntPtr.Zero);
			return;
		}

		try
		{
			var app = new App();
			app.InitializeComponent();
			app.Run();
		}
		finally
		{
			Shot.FreePool();
			_mtx.ReleaseMutex();
			_mtx.Dispose();
		}
	}
}
