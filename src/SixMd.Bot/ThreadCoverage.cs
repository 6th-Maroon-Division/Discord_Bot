namespace SixMd.Bot;
public enum ThreadList { Active, PublicArchived, PrivateArchived, JoinedPrivateArchived }
public sealed record ThreadParent(string Id, bool CanRead, bool CanManagePrivate, bool SupportsPrivate);
public sealed record HistoryCoverage(InventoryItem[] Channels, Issue[] Issues);
public interface IThreadSource
{
    IAsyncEnumerable<InventoryItem> List(ThreadParent parent, ThreadList list, CancellationToken ct);
}
public static class ThreadCoverage
{
    // Bounds discovery work; reaching the bound is reported as incomplete coverage.
    public const int StreamLimit = 1000;
    public static async Task<HistoryCoverage> Discover(IEnumerable<InventoryItem> channels, IEnumerable<ThreadParent> parents, IThreadSource source, CancellationToken ct)
    {
        var targets = channels.DistinctBy(c => c.Id).ToDictionary(c => c.Id);
        var issues = new List<Issue>();
        foreach (var parent in parents.DistinctBy(p => p.Id)) {
            ct.ThrowIfCancellationRequested();
            if (!parent.CanRead) { issues.Add(new("history_permission_missing", "warning", ResourceId: parent.Id)); continue; }
            var lists = new List<ThreadList> { ThreadList.Active, ThreadList.PublicArchived };
            if (parent.SupportsPrivate) {
                lists.Add(parent.CanManagePrivate ? ThreadList.PrivateArchived : ThreadList.JoinedPrivateArchived);
                if (!parent.CanManagePrivate) issues.Add(new("private_thread_coverage_limited", "warning", ResourceId: parent.Id));
            }
            foreach (var list in lists) {
                try {
                    var count = 0;
                    await foreach (var thread in source.List(parent, list, ct).WithCancellation(ct)) {
                        targets.TryAdd(thread.Id, thread);
                        if (++count >= StreamLimit) { issues.Add(new("thread_discovery_limit", "warning", ResourceId: parent.Id)); break; }
                    }
                } catch (Exception e) when (e is ActionFailure or Discord.Net.HttpException or HttpRequestException or TimeoutException) {
                    issues.Add(new("thread_discovery_failed", "warning", ResourceId: parent.Id));
                }
            }
        }
        return new(targets.Values.ToArray(), issues.Distinct().ToArray());
    }
    public static bool CanWrite(bool view, bool sendInThreads, bool archived, bool locked, bool manageThreads, bool privateThread, bool joined) => view && sendInThreads && !archived && (!locked || manageThreads) && (!privateThread || joined || manageThreads);
}
