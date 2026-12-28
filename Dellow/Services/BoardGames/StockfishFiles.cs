using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary>
/// The chess program Stockfish. It is not a part of Dellow: it is only downloaded if the user asks for it, from its own page, and
/// runs as a program of its own.
/// </summary>
/// <param name="folder"> Where it is kept. Nothing else should be in there. </param>
public sealed class StockfishFiles(string folder)
{
    public const string Version = "19";
    public const int DownloadMegabytes = 78;

    private const string Address
        = "https://github.com/official-stockfish/Stockfish/releases/download/sf_19/stockfish-windows-x86-64-universal.zip";
    /// <summary> The checksum on the page of the release. Nothing else is ever unpacked or run. </summary>
    private const string Checksum = "3C8BF1F9EA66A09350A40DF4F632288285AC206D99F33AB5842C408FC30B48A7";
    private const long DownloadSize = 81_431_614;
    private const string ProgramEntry = "stockfish/stockfish-windows-x86-64-universal.exe";
    private const string LicenseEntry = "stockfish/Copying.txt";

    /// <summary> The version is in the name, so that another one is never taken for it. </summary>
    public string ProgramPath { get; } = Path.Combine(folder, $"stockfish-{Version}.exe");

    public bool IsInstalled
        => File.Exists(ProgramPath);

    /// <param name="report"> Gets the progress, from 0 to 1. </param>
    public async Task InstallAsync(Action<float> report, CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        var archivePath = Path.Combine(folder, $"{Guid.NewGuid():N}.download");
        var programPath = $"{archivePath}.exe";
        try
        {
            await DownloadAsync(archivePath, report, token).ConfigureAwait(false);
            await using (var archive = await ZipFile.OpenReadAsync(archivePath, token).ConfigureAwait(false))
            {
                await ExtractAsync(archive, LicenseEntry, Path.Combine(folder, "License of Stockfish.txt"), token).ConfigureAwait(false);
                await ExtractAsync(archive, ProgramEntry, programPath, token).ConfigureAwait(false);
            }

            // It only gets its name once it is complete.
            File.Move(programPath, ProgramPath, true);
        }
        finally
        {
            DeleteIfThere(archivePath);
            DeleteIfThere(programPath);
        }
    }

    public void Remove()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
    }

    private static async Task DownloadAsync(string path, Action<float> report, CancellationToken token)
    {
        using var client = new HttpClient();
        using var response = await client.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using (var target = File.Create(path))
        {
            var buffer = new byte[128 * 1024];
            long total = 0;
            while (true)
            {
                // Without this, a connection that hangs would never end.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                int count;
                try
                {
                    count = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("The download stopped. Try it again.");
                }

                if (count == 0)
                    break;

                total += count;
                if (total > DownloadSize)
                    throw new InvalidDataException("The download is larger than it should be.");

                await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                report((float)total / DownloadSize);
            }
        }

        await using var file = File.OpenRead(path);
        var checksum = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (checksum != Checksum)
            throw new InvalidDataException("The download is not the file that was expected, so it was thrown away.");
    }

    private static async Task ExtractAsync(ZipArchive archive, string name, string path, CancellationToken token)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"{name} is missing in the download.");
        await entry.ExtractToFileAsync(path, true, token).ConfigureAwait(false);
    }

    private static void DeleteIfThere(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not delete {path}: {ex.Message}");
        }
    }
}
