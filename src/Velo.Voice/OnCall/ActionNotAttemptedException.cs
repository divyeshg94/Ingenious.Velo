namespace Velo.Voice.OnCall;

/// <summary>
/// Thrown before an on-call action leaves Velo (missing configuration, no contact), so the caller can be
/// told plainly that nothing happened. Any other failure after a request was sent is treated as unknown.
/// </summary>
public sealed class ActionNotAttemptedException(string message) : InvalidOperationException(message);
