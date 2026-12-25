using System.Diagnostics;
using System.Threading;
using Dellow.Common;
using Dellow.Features.Mcdf;
using Dellow.Features.Pcp;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.Services.SelfTest;

/// <summary>
/// Goes through what can be tried without changing anything: it opens every saved look with the files of the game, draws it,
/// mixes and converts some in memory or in a temporary folder, and exports some. The results only go to the Dalamud log,
/// so that they can be checked without anyone clicking through the plugin.
/// </summary>
/// <param name="draw"> Runs something where the graphics card can be used. </param>
internal sealed class SelfTestRunner(Func<GameRaceData> createGameData, ISnapshotChangedItemService changedItemService,
    string workingDirectory, Func<SkeletonLibrary?> createSkeletons, IPmpExportManager pmp, IMcdfManager mcdf,
    IPcpManager pcp, Func<Action, Task> draw, Action<string> log)
{
    private const int MixCount = 10;
    private const int ConversionCount = 3;
    private const int ExportCount = 3;
    private const int ProblemsPerCheck = 8;

    private static readonly RaceConversionParts[] MixParts =
    [
        RaceConversionParts.Head, RaceConversionParts.Body, RaceConversionParts.Hands, RaceConversionParts.Legs,
        RaceConversionParts.Feet, RaceConversionParts.Accessories, RaceConversionParts.Hair, RaceConversionParts.Tail,
        RaceConversionParts.Eyes, RaceConversionParts.Makeup, RaceConversionParts.Tattoos
    ];

    private int _passed;
    private int _failed;

    public (int Passed, int Failed) Result
        => (_passed, _failed);

    public async Task RunAsync(Action<float> progress, CancellationToken token)
    {
        var looks = Directory.Exists(workingDirectory)
            ? Directory.GetDirectories(workingDirectory)
                .Where(path => File.Exists(SnapshotPaths.From(path).SnapshotFile))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];
        var mixCount = looks.Length < 2 ? 0 : Math.Min(MixCount, looks.Length);
        var total = looks.Length + mixCount + Math.Min(ConversionCount, looks.Length) + Math.Min(ExportCount, looks.Length);
        var done = 0;
        log($"Started with {looks.Length} looks.");

        GameRaceData? game = null;
        await CheckAsync("Game files", () =>
        {
            game = createGameData();
            return Task.FromResult<IReadOnlyList<string>>([]);
        }).ConfigureAwait(false);
        if (game == null)
            return;

        ModelRenderer? renderer = null;
        var temporary = Path.Combine(Path.GetTempPath(), $"DellowSelfTest_{Guid.NewGuid():N}");
        try
        {
            foreach (var path in looks)
            {
                await NextAsync($"Look '{Path.GetFileName(path)}'", async () =>
                {
                    var reader = await SnapshotModelReader.OpenAsync(game, changedItemService, path).ConfigureAwait(false);
                    var model = reader.ReadCharacter(reader.Parts.ToHashSet());
                    var problems = model.Problems.ToList();
                    await draw(() =>
                    {
                        renderer ??= new ModelRenderer(Svc.PluginInterface.UiBuilder.DeviceHandle);
                        problems.AddRange(renderer.SetModel(model));
                        var distance = model.Bounds.Radius / MathF.Sin(ModelRenderer.FieldOfView / 2f);
                        renderer.Draw(512, 512,
                            new ViewerCamera(model.Bounds.Center + Vector3.UnitZ * distance, model.Bounds.Center, 1f));
                    }).ConfigureAwait(false);
                    if (model.Meshes.Count == 0)
                        throw new InvalidDataException("There is nothing to show.");

                    return problems;
                }).ConfigureAwait(false);
            }

            var composer = new OutfitLabComposer(createGameData, changedItemService);
            for (var i = 0; i < mixCount; ++i)
            {
                // Spread over the list, and each character gets the pieces of another one.
                var character = looks[i * looks.Length / mixCount];
                var source = looks[(i * looks.Length / mixCount + looks.Length / 2) % looks.Length];
                await NextAsync($"Mix of '{Path.GetFileName(source)}' on '{Path.GetFileName(character)}'", async () =>
                {
                    var mix = await composer.ComposeAsync(character, null,
                        [.. MixParts.Select(part => new OutfitLabChoice(part, source))], createSkeletons()).ConfigureAwait(false);
                    var reader = await SnapshotModelReader.OpenAsync(game, changedItemService, mix.Look, [], null)
                        .ConfigureAwait(false);
                    var model = reader.ReadCharacter(reader.Parts.ToHashSet());
                    return mix.Problems.Concat(model.Problems).ToList();
                }).ConfigureAwait(false);
            }

            foreach (var path in looks.Take(ConversionCount))
            {
                await NextAsync($"Race conversion of '{Path.GetFileName(path)}'", async () =>
                {
                    var look = await SnapshotMixer.ReadLookAsync(path).ConfigureAwait(false);
                    var (clan, female) = SnapshotRaceConverter.GetClan(look.Design);
                    var target = clan is SubRace.Raen or SubRace.Xaela ? SubRace.SeekerOfTheSun : SubRace.Raen;
                    var folder = Path.Combine(temporary, "converted", Path.GetFileName(path));
                    Directory.CreateDirectory(folder);
                    var result = await SnapshotRaceConverter.CreateAsync(game, folder, path, "Converted",
                        new RaceConversionOptions(target, female, null,
                            RaceConversionParts.Outfit | RaceConversionParts.Hair | RaceConversionParts.Tail),
                        createSkeletons()).ConfigureAwait(false);
                    var reader = await SnapshotModelReader
                        .OpenAsync(game, changedItemService, Path.Combine(folder, "Converted")).ConfigureAwait(false);
                    var model = reader.ReadCharacter(reader.Parts.ToHashSet());
                    return result.Problems.Concat(model.Problems).ToList();
                }).ConfigureAwait(false);
            }

            foreach (var path in looks.Take(ExportCount))
            {
                await NextAsync($"Exports of '{Path.GetFileName(path)}'", async () =>
                {
                    Directory.CreateDirectory(temporary);
                    var file = Path.Combine(temporary, "export");
                    await pmp.SnapshotToPMPAsync(path, file + ".pmp").ConfigureAwait(false);
                    await mcdf.ExportMcdf(path, file + ".mcdf", null, null).ConfigureAwait(false);
                    await pcp.ExportPcp(path, file + ".pcp", null, null, null, null).ConfigureAwait(false);
                    var missing = new[] { ".pmp", ".mcdf", ".pcp" }
                        .Where(end => new FileInfo(file + end) is not { Exists: true, Length: > 0 }).ToArray();
                    if (missing.Length > 0)
                        throw new IOException($"No file was written for {string.Join(", ", missing)}.");

                    foreach (var end in new[] { ".pmp", ".mcdf", ".pcp" })
                        File.Delete(file + end);
                    return [];
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            if (renderer != null)
                try
                {
                    await draw(renderer.Dispose).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Still queued, so it is freed with the next frame.
                }

            try
            {
                if (Directory.Exists(temporary))
                    Directory.Delete(temporary, true);
            }
            catch (Exception ex)
            {
                log($"The temporary folder {temporary} could not be removed: {ex.Message}");
            }
        }

        return;

        async Task NextAsync(string name, Func<Task<IReadOnlyList<string>>> check)
        {
            token.ThrowIfCancellationRequested();
            await CheckAsync(name, check).ConfigureAwait(false);
            progress(++done / (float)total);
        }
    }

    private async Task CheckAsync(string name, Func<Task<IReadOnlyList<string>>> check)
    {
        var watch = Stopwatch.StartNew();
        // Written first, so that the log says where the game stopped if it does.
        log($"Trying: {name}");
        try
        {
            var problems = await check().ConfigureAwait(false);
            ++_passed;
            log($"OK: {name} ({watch.ElapsedMilliseconds} ms, {problems.Count} notes)");
            foreach (var problem in problems.Take(ProblemsPerCheck))
                log($"  Note: {problem}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ++_failed;
            log($"FAILED: {name} ({watch.ElapsedMilliseconds} ms): {ex}");
        }
    }
}
