using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenSlop.Updates;

internal sealed record UpdatePackage(string Version, long Size, string Sha256)
{
	private const string Releases = "https://github.com/NoobCock/ScreenSlop/releases";
	private const int MaxBytes = 128 * 1024 * 1024;
	private static readonly string Cache = Path.Combine(Path.GetTempPath(), "ScreenSlop", "Updates");
	public static string Current => typeof(App).Assembly.GetName().Version!.ToString(3);

	private static readonly HttpClient Client = new()
	{
		Timeout = TimeSpan.FromSeconds(25),
		MaxResponseContentBufferSize = 16384,
		DefaultRequestHeaders = { { "User-Agent", "ScreenSlop/" + Current } }
	};

	public static async Task<UpdatePackage?> CheckAsync(CancellationToken token)
	{
		string json = await Client.GetStringAsync($"{Releases}/latest/download/update.json", token);
		var info = JsonSerializer.Deserialize<UpdatePackage>(json, JsonSerializerOptions.Web);
		if (info == null || !System.Version.TryParse(info.Version, out var v) || v.Build < 0 ||
			v.ToString(3) != info.Version || info.Size is <= 0 or > MaxBytes ||
			info.Sha256 is not { Length: 64 })
			throw new InvalidDataException();
		_ = Convert.FromHexString(info.Sha256);
		return v > System.Version.Parse(Current) ? info : null;
	}

	public async Task<string> DownloadAsync(IProgress<int> progress, CancellationToken token)
	{
		// The manifest selects only a version. It cannot redirect execution to another repository.
		string url = $"{Releases}/download/v{Version}/ScreenSlop-{Version}-win64-setup.exe";
		using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
		response.EnsureSuccessStatusCode();
		if (response.Content.Headers.ContentLength is long length && length != Size)
			throw new InvalidDataException();

		Directory.CreateDirectory(Cache);
		string file = Path.Combine(Cache, $"ScreenSlop-{Guid.NewGuid():N}.exe");
		byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
		try
		{
			await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
			await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
			int last = -1;
			while (true)
			{
				int n = await input.ReadAsync(buffer, token).ConfigureAwait(false);
				if (n == 0) break;
				if (output.Position + n > Size) throw new InvalidDataException();
				await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
				int percent = (int) (output.Position * 100 / Size);
				if (percent != last) progress.Report(last = percent);
			}
			if (output.Position != Size) throw new InvalidDataException();
			return file;
		}
		catch
		{
			Discard(file);
			throw;
		}
		finally { ArrayPool<byte>.Shared.Return(buffer); }
	}

	public async Task<bool> InstallAsync(string file, bool portable, Func<bool> canExit, CancellationToken token)
	{
		// Deny writes and renames between verification and CreateProcess.
		using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
		byte[] digest = await SHA256.HashDataAsync(stream, token);
		if (!digest.AsSpan().SequenceEqual(Convert.FromHexString(Sha256)) ||
			FileVersionInfo.GetVersionInfo(file).FileVersion?.Trim() != Version + ".0")
			throw new InvalidDataException();

		token.ThrowIfCancellationRequested();
		if (!canExit()) return false;
		var start = new ProcessStartInfo(file)
		{
			UseShellExecute = false,
			WorkingDirectory = AppContext.BaseDirectory,
			ArgumentList = { "/UPDATE=1", "/SILENT", "/SP-", "/NORESTART", "/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) }
		};
		if (portable) start.ArgumentList.Add("/PORTABLE=1");
		using var process = Process.Start(start) ?? throw new IOException();
		return true;
	}

	public static void Discard(string file)
	{
		try { File.Delete(file); }
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}

	public static void CleanCache()
	{
		try
		{
			if (!Directory.Exists(Cache)) return;
			foreach (string file in Directory.EnumerateFiles(Cache, "ScreenSlop-*.exe"))
				if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file)["ScreenSlop-".Length..], "N", out _))
					Discard(file);
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}
}
