namespace Namerre.Application.Renaming;

/// <summary>
/// Workload limits enforced on every request and job. Configuration (<c>Namerre:Limits</c>) may change them within
/// the <c>Ceiling</c> constants. Runs take any number of files unless <see cref="MaxFilesPerRun"/> sets a positive
/// limit (<see cref="UnlimitedFiles"/>, the default, means none).
/// </summary>
public sealed record RenameLimits(int MaxFilesPerRun = RenameLimits.DefaultFiles,
    int MaxStepsPerRun = RenameLimits.DefaultSteps, int MaxQueuedJobs = RenameLimits.DefaultQueuedJobs,
    int MaxConcurrentPreviews = RenameLimits.DefaultConcurrentPreviews)
{
    /// <summary>A <see cref="MaxFilesPerRun"/> of zero places no limit on a run's files.</summary>
    public const int UnlimitedFiles = 0;
    public const int DefaultFiles = UnlimitedFiles;
    public const int DefaultSteps = 32;
    public const int DefaultQueuedJobs = 32;
    public const int DefaultConcurrentPreviews = 4;
    public const int CeilingSteps = 64;
    public const int CeilingQueuedJobs = 256;
    public const int CeilingConcurrentPreviews = 16;
    /// <summary>
    /// Longest accepted file ID. Clients and watch folders use the source path as the ID, so it matches the path limit.
    /// </summary>
    public const int MaxFileIdLength = 2048;

    public static RenameLimits Default { get; } = new();

    /// <summary>Whether a run of <paramref name="count"/> files is allowed: at least one, and within the limit if any.</summary>
    public bool AllowsFiles(int count) => count >= 1 && (MaxFilesPerRun == UnlimitedFiles || count <= MaxFilesPerRun);

    /// <summary>
    /// Whether the file limit is zero (none) or positive and every other limit is between 1 and its ceiling.
    /// </summary>
    public bool IsValid => MaxFilesPerRun >= UnlimitedFiles && MaxStepsPerRun is >= 1 and <= CeilingSteps
        && MaxQueuedJobs is >= 1 and <= CeilingQueuedJobs
        && MaxConcurrentPreviews is >= 1 and <= CeilingConcurrentPreviews;
}
