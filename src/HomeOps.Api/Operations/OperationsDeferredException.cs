namespace HomeOps.Api.Operations;

// No source contact occurred. Preserve the preceding attempt and its evidence watermark.
internal sealed class OperationsDeferredException() : Exception("Collection deferred until the source permits another request.");
