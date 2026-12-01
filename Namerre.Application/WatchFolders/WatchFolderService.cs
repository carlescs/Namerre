using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Namerre.Application.Folders;
using Namerre.Application.Renaming.Pipeline;
using Namerre.Application.Renaming;
using Namerre.Application.Renaming.Metadata;
using Namerre.Application.Renaming.Plans;
using Namerre.Application.Renaming.Plugins;
using Namerre.Application.Renaming.Presets;
using Namerre.Application.Renaming.Runs;

namespace Namerre.Application.WatchFolders;

/// <summary>
/// Renames new files in the configured watch folders with their preset. Each scan first advances the folder's
/// batch in flight (executes its prepared plan, then records the run's outcome). Without one, it lists the folder,
/// waits until a file's size and modification time have stayed the same for <see cref="WatchFolderSettings.StableFor"/>,
/// previews the stable files, and prepares a normal plan from the ones that can be renamed, so journaling, history and
/// rollback work as for any run. A file that fails is retried with exponential back-off and ignored after
/// <see cref="WatchFolderSettings.MaxAttempts"/> until it changes. TMDB steps only run with an explicit
/// <see cref="WatchFolderSettings.TmdbAutoConfirm"/> threshold: a suggestion below it fails the file.
/// </summary>
public sealed class WatchFolderService(IWatchFolderConfiguration configuration, IWatchedFileStore files,
    IRenameService renames, PipelineEngine pipeline, PresetService presets, IPresetStore presetStore,
    TmdbSuggester suggester, IFolderBrowser folders, IRenameFileSystem fileSystem, IWatchFolderDiagnostics diagnostics,
    ILogger<WatchFolderService> logger, TimeProvider? clock = null)
    : IWatchFolders
{
    public const string OriginPrefix = "watch:";
    /// <summary>Longest wait between attempts of a failing file.</summary>
    public static readonly TimeSpan MaxBackOff = TimeSpan.FromHours(24);
    private const int MaxProblemsListed = 100;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, FolderState> states = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim scanning = new(1);

    private IReadOnlyList<WatchFolderSettings> Settings => configuration.Folders;

    /// <summary>Scans every folder whose interval has passed; the worker calls this every few seconds.</summary>
    public async Task Scan(CancellationToken cancellationToken)
    {
        if (!await scanning.WaitAsync(0, cancellationToken)) return;
        try
        {
            foreach (var settings in Settings)
            {
                var state = State(settings.Name);
                var now = time.GetUtcNow();
                if (state.LastScanAt is { } last && now - last < settings.Interval) continue;
                state.LastScanAt = now;
                IWatchScan? scan = null;
                try
                {
                    if (files.IsPaused(settings.Name)) continue;
                    scan = diagnostics.StartScan(settings.Name);
                    var previous = state.Error;
                    state.Error = await ScanFolder(settings, state, scan, cancellationToken);
                    if (state.Error is not null && state.Error != previous)
                        logger.LogWarning("Watch folder {Folder} cannot run: {Problem}", settings.Name, state.Error);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (RenameException exception)
                {
                    // Busy TMDB, a full queue or pending recovery: nothing is held against the files; try next interval.
                    state.Error = exception.Message;
                    scan?.Fail(exception);
                    logger.LogInformation("Watch folder {Folder} postponed: {Code}", settings.Name, exception.Code);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or FolderBrowserException or WatchFolderStoreException)
                {
                    state.Error = exception is FolderBrowserException browser
                        ? browser.Message : "The folder or the database could not be read. The next scan tries again.";
                    scan?.Fail(exception);
                    logger.LogWarning(exception, "Watch folder {Folder} scan failed", settings.Name);
                }
                finally { scan?.Dispose(); }
            }
        }
        finally { scanning.Release(); }
    }

    public IReadOnlyList<WatchFolderStatus> List() => Settings.Select(Status).ToArray();

    public WatchFolderStatus SetPaused(string name, bool paused)
    {
        var settings = Find(name);
        files.SetPaused(settings.Name, paused);
        // Resuming scans right away instead of waiting out the interval.
        if (!paused) State(settings.Name).LastScanAt = null;
        return Status(settings);
    }

    public WatchFolderStatus Retry(string name, string path)
    {
        var settings = Find(name);
        if (files.Remove(settings.Name, path, WatchFileState.Failed, WatchFileState.Ignored) == 0)
            throw new RenameException("NotFound", "This file has no failure to retry.", 404);
        State(settings.Name).LastScanAt = null;
        return Status(settings);
    }

    private async Task<string?> ScanFolder(WatchFolderSettings settings, FolderState state, IWatchScan scan,
        CancellationToken cancellationToken)
    {
        // One batch at a time per folder: the next one starts when this one has finished.
        if (await Advance(settings, cancellationToken)) return null;
        if (presetStore.Find(settings.Preset) is not { } record)
            return $"Preset {settings.Preset} does not exist. Create it or change the watch folder's Preset.";
        var preset = presets.Get(record.Id);
        if (preset.UnknownSteps.Count > 0)
            return $"Preset {preset.Name} has steps this server no longer knows. Edit and save it again.";
        var tmdb = preset.Plugins.FirstOrDefault(p => p.Enabled && p.TypeId == "tmdb");
        if (tmdb is not null && (settings.TmdbAutoConfirm is null || settings.TmdbMediaType is null))
            return $"Preset {preset.Name} has a TMDB step, which needs explicit confirmation. Set TmdbMediaType and "
                + "TmdbAutoConfirm on the watch folder to accept suggestions above a confidence, or remove the step.";
        var candidates = await Stable(settings, state, cancellationToken);
        scan.Candidates(candidates.Count);
        if (candidates.Count == 0) return null;
        await Process(settings, preset, tmdb, candidates, cancellationToken);
        return null;
    }

    /// <summary>Moves the batch in flight forward; true while one is still running.</summary>
    private async Task<bool> Advance(WatchFolderSettings settings, CancellationToken cancellationToken)
    {
        var queued = files.List(settings.Name, WatchFileState.Queued);
        if (queued.Count == 0) return false;
        foreach (var batch in queued.GroupBy(f => (f.PlanId, f.RunId)))
        {
            var rows = batch.ToList();
            if (batch.Key.RunId is null)
            {
                PlanView plan;
                try { plan = await renames.GetPlan(batch.Key.PlanId!, cancellationToken); }
                catch (RenameException exception) when (exception.Code == "NotFound")
                {
                    Fail(settings, rows, "The prepared plan was deleted.");
                    continue;
                }
                if (plan.Status == "Failed")
                    Fail(settings, rows, plan.Issues.FirstOrDefault()?.Message ?? "Preparation failed.");
                else if (plan.Status == "Ready")
                {
                    // The plan ID doubles as the operation ID, so a retried execution never starts a second run.
                    var accepted = await renames.Execute(plan.Id,
                        new ExecuteRequest(plan.Version, Guid.ParseExact(plan.Id, "N").ToString()), cancellationToken);
                    files.Save(rows.Select(row => row with { RunId = accepted.Id }).ToArray());
                }
                continue;
            }
            RunView run;
            try { run = await renames.GetRun(batch.Key.RunId, cancellationToken); }
            catch (RenameException exception) when (exception.Code == "NotFound")
            {
                Fail(settings, rows, "The run was deleted.");
                continue;
            }
            if (run.Status == "Completed") Finish(settings, rows, run);
            else if (run.Status is "RecoveryRequired" or "Recovered" or "RecoveryQueued" or "Recovering")
                Fail(settings, rows, run.Error ?? "The run was interrupted. Inspect it in the run history.");
        }
        return files.Count(settings.Name, WatchFileState.Queued) > 0;
    }

    /// <summary>Files whose fingerprint has been stable long enough and that are due, in path order.</summary>
    private async Task<List<(string Path, long Size, long Ticks)>> Stable(WatchFolderSettings settings, FolderState state,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = files.List(settings.Name).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var result = new List<(string, long, long)>();
        await foreach (var file in Files(settings.Path, settings.Recursive, cancellationToken))
        {
            seen.Add(file.Path);
            var fingerprint = (file.Size, file.Ticks);
            if (!state.Observed.TryGetValue(file.Path, out var observed) || observed.Fingerprint != fingerprint)
            {
                state.Observed[file.Path] = (fingerprint, now);
                continue;
            }
            if (now - observed.Since < settings.StableFor) continue;
            if (rows.TryGetValue(file.Path, out var row) && row.Matches(file.Size, file.Ticks)
                && (row.State is WatchFileState.Done or WatchFileState.Ignored or WatchFileState.Queued
                    || (row.State == WatchFileState.Failed && row.NextAttemptAt > now)))
                continue;
            result.Add((file.Path, file.Size, file.Ticks));
        }
        foreach (var path in state.Observed.Keys.Where(path => !seen.Contains(path)).ToArray())
            state.Observed.Remove(path);
        var ordered = result.OrderBy(f => f.Item1, StringComparer.Ordinal);
        var limit = pipeline.Limits.MaxFilesPerRun;
        return (limit == RenameLimits.UnlimitedFiles ? ordered : ordered.Take(limit)).ToList();
    }

    private async IAsyncEnumerable<(string Path, long Size, long Ticks)> Files(string folder, bool recursive,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out var current))
        {
            // The browser skips links, junctions and Namerre's own staging files.
            var listing = await folders.Browse(current, cancellationToken);
            foreach (var file in listing.Files.Where(file => !HiddenEntries.IsHidden(file.Name)))
                yield return ((listing.Path.Length == 0 ? "" : listing.Path + "/") + file.Name, file.Length,
                    DateTime.SpecifyKind(file.LastModifiedUtc, DateTimeKind.Utc).Ticks);
            if (!recursive) continue;
            foreach (var directory in listing.Directories.Where(d => !HiddenEntries.IsHidden(d.Name)).Reverse())
                pending.Push(directory.Path);
        }
    }

    private async Task Process(WatchFolderSettings settings, PresetView preset, PluginInstance? tmdb,
        List<(string Path, long Size, long Ticks)> candidates, CancellationToken cancellationToken)
    {
        var fingerprints = candidates.ToDictionary(c => c.Path, c => (c.Size, c.Ticks), StringComparer.Ordinal);
        var request = presets.Pipeline(preset, candidates.Select(c => new FileInput(c.Path, c.Path)).ToArray(),
            settings.IncludeCompanions);
        var preview = await pipeline.Preview(request, cancellationToken);
        var failures = new Dictionary<string, string>(StringComparer.Ordinal);
        if (tmdb is not null)
        {
            var hash = TmdbPlugin.OptionsHash(tmdb.Options);
            var language = tmdb.Options.TryGetProperty("language", out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String && value.GetString() is { Length: > 0 } text
                    ? text : "en-US";
            var selections = new List<MetadataSelection>();
            foreach (var file in preview.Files)
            {
                var step = file.Steps.FirstOrDefault(s => s.InstanceId == tmdb.InstanceId
                    && s.Error is { Code: "MetadataRequired" });
                if (step is null) continue;
                // TMDB being busy or rate-limited propagates, so the batch waits for the next scan without failures.
                var suggestion = await suggester.Suggest(new(settings.TmdbMediaType!, file.Id, step.InstanceId,
                    step.InputPath, hash, language), cancellationToken);
                if (suggestion.Match?.ConfirmationToken is { } token && suggestion.Confidence >= settings.TmdbAutoConfirm)
                    selections.Add(new(file.Id, step.InstanceId, step.InputPath, hash, token));
                else
                    failures[file.Id] = suggestion.Match is null
                        ? suggestion.Problem ?? "No TMDB match was found."
                        : $"The TMDB suggestion ({suggestion.Match.Title}, {Percent(suggestion.Confidence)}) is below the "
                            + $"{Percent(settings.TmdbAutoConfirm!.Value)} auto-confirm threshold. Rename it by hand.";
            }
            if (selections.Count > 0)
            {
                request = request with { Selections = selections };
                preview = await pipeline.Preview(request, cancellationToken);
            }
        }
        foreach (var file in preview.Files.Where(f => f.Issues.Count > 0 && !failures.ContainsKey(f.Id)))
            failures[file.Id] = file.Issues[0].Message;
        // A video and its related files go together: one failing member holds back the group.
        foreach (var group in preview.Files.GroupBy(f => f.CompanionOf ?? f.Id).Where(g => g.Any(f => failures.ContainsKey(f.Id))))
            foreach (var file in group.Where(f => !failures.ContainsKey(f.Id)))
                failures[file.Id] = "Waits for a related file that cannot be renamed.";
        var ready = preview.Files.Where(f => !failures.ContainsKey(f.Id)).ToArray();
        var unchanged = ready.All(f => f.Unchanged);
        var now = time.GetUtcNow();
        var changes = new List<WatchedFile>();
        foreach (var (path, error) in failures) changes.Add(FailRow(settings, path, fingerprints[path], error, now));
        // Names the preset leaves as they are need no run.
        if (unchanged)
            foreach (var file in ready)
                changes.Add(Record(settings.Name, file.Id, fingerprints[file.Id], WatchFileState.Done, now));
        files.Save(changes);
        if (failures.Count > 0)
            logger.LogInformation("Watch folder {Folder}: {Count} files cannot be renamed", settings.Name, failures.Count);
        if (unchanged) diagnostics.Files(settings.Name, WatchOutcome.Unchanged, ready.Length);
        if (ready.Length == 0 || unchanged) return;
        var ids = ready.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var subset = request with
        {
            Files = request.Files.Where(f => ids.Contains(f.Id)).ToArray(),
            Selections = (request.Selections ?? []).Where(s => ids.Contains(s.FileId)).ToArray()
        };
        var accepted = await renames.Prepare(subset, OriginPrefix + settings.Name, cancellationToken);
        files.Save(ids.Select(id => Record(settings.Name, id, fingerprints[id], WatchFileState.Queued, now)
            with { PlanId = accepted.Id, RunId = null }).ToArray());
        diagnostics.Files(settings.Name, WatchOutcome.Prepared, ids.Count);
        logger.LogInformation("Watch folder {Folder} prepared plan {Plan} for {Count} files", settings.Name, accepted.Id, ids.Count);
    }

    private void Finish(WatchFolderSettings settings, List<WatchedFile> rows, RunView run)
    {
        var now = time.GetUtcNow();
        var done = new List<WatchedFile>();
        var removals = new List<(string, string)>();
        foreach (var row in rows)
        {
            // The renamed file is recorded under its new path, so a target inside the folder is not taken again.
            var target = run.Files.FirstOrDefault(f => f.Id == row.Path)?.TargetPath ?? row.Path;
            (long, long) fingerprint = (row.Size, row.ModifiedTicks);
            try
            {
                var facts = fileSystem.Facts(target);
                fingerprint = (facts.Size, facts.ModifiedUtc.UtcTicks);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or RenameException or ArgumentException) { }
            if (target != row.Path) removals.Add((row.Folder, row.Path));
            done.Add(Record(settings.Name, target, fingerprint, WatchFileState.Done, now)
                with { PlanId = run.PlanId, RunId = run.Id });
        }
        files.Save(done, removals);
        diagnostics.Files(settings.Name, WatchOutcome.Completed, rows.Count);
        logger.LogInformation("Watch folder {Folder} renamed {Count} files in run {RunId}", settings.Name, rows.Count, run.Id);
    }

    private void Fail(WatchFolderSettings settings, List<WatchedFile> rows, string error)
    {
        var now = time.GetUtcNow();
        files.Save(rows.Select(row => FailRow(settings, row.Path, (row.Size, row.ModifiedTicks), error, now)).ToArray());
        logger.LogWarning("Watch folder {Folder}: a batch of {Count} files failed: {Error}", settings.Name, rows.Count, error);
    }

    private WatchedFile FailRow(WatchFolderSettings settings, string path, (long Size, long Ticks) fingerprint,
        string error, DateTimeOffset now)
    {
        var existing = files.Get(settings.Name, path);
        // A changed file starts counting again.
        var attempts = (existing is not null && existing.Matches(fingerprint.Size, fingerprint.Ticks)
            ? existing.Attempts : 0) + 1;
        var state = attempts >= settings.MaxAttempts ? WatchFileState.Ignored : WatchFileState.Failed;
        var row = Record(settings.Name, path, fingerprint, state, now, existing) with
        {
            Attempts = attempts,
            Error = error.Length > 500 ? error[..500] : error,
            PlanId = null,
            RunId = null,
            NextAttemptAt = state == WatchFileState.Ignored ? null : now + BackOff(settings.Interval, attempts)
        };
        diagnostics.Files(settings.Name, state == WatchFileState.Ignored ? WatchOutcome.Ignored : WatchOutcome.Failed, 1);
        if (state == WatchFileState.Ignored)
            logger.LogWarning("Watch folder {Folder} ignores {Path} after {Attempts} failed attempts until it changes",
                settings.Name, path, attempts);
        return row;
    }

    private static string Percent(double value)
        => Math.Round(value * 100).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";

    /// <summary>The interval after the first failure, doubling with each further one, at most <see cref="MaxBackOff"/>.</summary>
    public static TimeSpan BackOff(TimeSpan interval, int attempts)
        => TimeSpan.FromTicks((long)Math.Min(MaxBackOff.Ticks, interval.Ticks * Math.Pow(2, Math.Max(0, attempts - 1))));

    /// <summary>
    /// The file's record moved to <paramref name="state"/>. Errors and the back-off reset when it is queued or done; the
    /// failed attempts survive queueing (so a plan or run that fails again keeps counting) and reset when the file is
    /// done or its fingerprint changed.
    /// </summary>
    private WatchedFile Record(string folder, string path, (long Size, long Ticks) fingerprint, WatchFileState state,
        DateTimeOffset now, WatchedFile? existing = null)
    {
        var previous = existing ?? files.Get(folder, path);
        var changed = previous is not null && !previous.Matches(fingerprint.Size, fingerprint.Ticks);
        var row = (previous ?? new WatchedFile(folder, path, 0, 0, state)) with
        {
            Size = fingerprint.Size,
            ModifiedTicks = fingerprint.Ticks,
            State = state,
            UpdatedAt = now
        };
        return state switch
        {
            WatchFileState.Done => row with { Attempts = 0, Error = null, NextAttemptAt = null },
            WatchFileState.Queued => row with { Attempts = changed ? 0 : row.Attempts, Error = null, NextAttemptAt = null },
            _ => row
        };
    }

    private WatchFolderStatus Status(WatchFolderSettings settings)
    {
        var state = State(settings.Name);
        var problems = files.Problems(settings.Name, MaxProblemsListed)
            .Select(f => new WatchedFileProblem(f.Path, f.State.ToString(), f.Attempts, f.Error, f.NextAttemptAt, f.UpdatedAt))
            .ToArray();
        return new(settings.Name, settings.Path, settings.Preset, files.IsPaused(settings.Name), state.LastScanAt,
            files.Count(settings.Name, WatchFileState.Queued), files.Count(settings.Name, WatchFileState.Done),
            state.Error, problems, settings.TmdbAutoConfirm);
    }

    private WatchFolderSettings Find(string name)
        => Settings.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new RenameException("NotFound", "The requested resource was not found.", 404);

    private FolderState State(string name) => states.GetOrAdd(name, _ => new FolderState());

    private sealed class FolderState
    {
        public DateTimeOffset? LastScanAt { get; set; }
        public string? Error { get; set; }
        /// <summary>Last fingerprint of each listed file and since when it has been unchanged.</summary>
        public Dictionary<string, ((long Size, long Ticks) Fingerprint, DateTimeOffset Since)> Observed { get; }
            = new(StringComparer.Ordinal);
    }
}
