namespace ShelfCheck;

public sealed record SeasonRepairRequest(Guid AuditRun, Guid[] Ids, bool AllMatching = false, string? Search = null);
public sealed record SeasonRepairState(Guid Id, Guid SeriesId, string Path, string Name, int Number, DateTime Created,
    DateTime Saved, DateTime? Premiere, string? Overview, Dictionary<string, string> Ids, string ProtectedHash);
public sealed record SeasonRepairRun(Guid Id, Guid AuditRun, string Mode, string State, DateTime CreatedUtc,
    DateTime UpdatedUtc, int Total, int Done = 0, string? Current = null, string? Message = null, Guid? SourceRun = null, bool Direct = false);
public sealed record SeasonRepairRow(Guid Id, Guid SeriesId, string SeriesName, string Name, string Status,
    SeasonIdSnapshot Snapshot, SeasonRepairState Before, Dictionary<string, string> Expected,
    string NfoPath, string OriginalHash, string? NewHash = null, string? Detail = null, string Phase = "Pending", Guid BackupRun = default);
public sealed record SeasonRepairReport(SeasonRepairRun? Run, Dictionary<string, int> Counts,
    List<SeasonRepairRow> Items, int Total, int Offset);
public sealed class SeasonRepairConflict(string message) : Exception(message);

public interface ISeasonRepairAccess
{
    SeasonRepairState Read(Guid id);
    // Must compare under a DB transaction and update ONLY changed season provider rows.
    void Commit(SeasonRepairState expected, Dictionary<string, string> desired, Action installFile);
    IDisposable ObserveFile(string path);
    bool ScanRunning { get; }
}
