namespace ShelfCheck;

public sealed class SeasonIdOperationGate
{
    private readonly object _gate = new();
    private string? _owner;
    public string? Owner { get { lock (_gate) return _owner; } }
    public IDisposable? Acquire(string owner)
    {
        lock (_gate)
        {
            if (_owner is not null) return null;
            _owner = owner; return new Lease(this);
        }
    }
    private sealed class Lease(SeasonIdOperationGate gate) : IDisposable
    {
        public void Dispose() { lock (gate._gate) gate._owner = null; }
    }
}
