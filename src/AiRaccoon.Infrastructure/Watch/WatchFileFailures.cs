using AiRaccoon.Core.Ingestion;
using AiRaccoon.Infrastructure.Ingestion;

namespace AiRaccoon.Infrastructure.Watch;

/// <summary>
///     Counts failed digests per file. A file is at fault once it failed <see cref="Limit" /> times
///     while other files of its watch succeeded.
/// </summary>
internal sealed class WatchFileFailures
{
    public const int Limit = 3;

    private readonly Dictionary<WatchKey, Failures> _files = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<WatchKey, long> _successes = new();

    /// <summary>Records a failure; true when the file is at fault.</summary>
    public bool RecordFailure(WatchKey watch, WatchKey file)
    {
        lock (_gate)
        {
            var successes = _successes.GetValueOrDefault(watch);
            var failures = _files.TryGetValue(file, out var previous)
                ? previous with { Count = previous.Count + 1 }
                : new Failures(1, successes);
            _files[file] = failures;
            return failures.Count >= Limit && successes > failures.SuccessesAtFirst;
        }
    }

    public void RecordSuccess(WatchKey watch, WatchKey file)
    {
        lock (_gate)
        {
            _files.Remove(file);
            _successes[watch] = _successes.GetValueOrDefault(watch) + 1;
        }
    }

    /// <summary>Drops the count of a path that no longer names the file, such as a rename source.</summary>
    public void Forget(WatchKey file)
    {
        lock (_gate)
        {
            _files.Remove(file);
        }
    }

    public void ForgetWatch(WatchKey watch)
    {
        lock (_gate)
        {
            _successes.Remove(watch);
            foreach (var file in _files.Keys
                         .Where(k => k.ProjectId == watch.ProjectId && IngestPath.IsWithinScope(k.Path, watch.Path))
                         .ToArray())
            {
                _files.Remove(file);
            }
        }
    }

    private readonly record struct Failures(int Count, long SuccessesAtFirst);
}
