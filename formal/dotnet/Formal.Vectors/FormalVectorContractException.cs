namespace Formal.Vectors;

/// <summary>
/// Thrown by <see cref="FormalVectors"/> / <see cref="FormalVector"/> when a committed formal vector file does not
/// match what a replay test expects (missing file, wrong shape, unknown op, missing or wrongly typed field). The
/// message always names the vector file, op, vector name and field so a Lean exporter rename is diagnosable at a
/// glance instead of surfacing as a bare <see cref="KeyNotFoundException"/>.
/// </summary>
public sealed class FormalVectorContractException(string message) : Exception(message);
