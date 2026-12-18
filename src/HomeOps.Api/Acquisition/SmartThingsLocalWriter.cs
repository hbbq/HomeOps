namespace HomeOps.Api.Acquisition;

public sealed class SmartThingsLocalWriter(MeasurementPersistenceService persistence)
{
    private Dictionary<int, decimal> _sessionContacts = [];

    public void ResetSession() => Interlocked.Exchange(ref _sessionContacts, []);

    public Task<string> WriteAsync(SmartThingsStreamEvent item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return item.Kind == "measurement"
            ? persistence.PersistLocalSmartThingsAsync(item, Volatile.Read(ref _sessionContacts), token)
            : Task.FromResult("invalid");
    }
}
