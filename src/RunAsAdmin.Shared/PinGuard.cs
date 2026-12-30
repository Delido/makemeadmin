namespace RunAsAdmin.Shared;

/// <summary>
/// Prüft die Eltern-PIN und bremst das Durchprobieren: nach fünf falschen Eingaben ist
/// die PIN fünf Minuten gesperrt, danach jeweils doppelt so lang (höchstens eine Stunde).
/// </summary>
public sealed class PinGuard(Func<DateTimeOffset>? now = null)
{
    private const int Tries = 5;
    private static readonly TimeSpan FirstLock = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestLock = TimeSpan.FromHours(1);

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private int _wrong;
    private TimeSpan _lock = FirstLock;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    /// <summary>true = PIN stimmt. Sonst steht in <paramref name="message"/> der Grund für die Anzeige.</summary>
    public bool Check(string? pin, string? storedHash, out string message)
    {
        // Unter der Sperre prüfen, damit parallele Anfragen das Limit nicht umgehen.
        lock (_gate)
        {
            var left = _lockedUntil - _now();
            if (left > TimeSpan.Zero)
            {
                message = $"Zu viele falsche PINs. Bitte in {(int)Math.Ceiling(left.TotalMinutes)} Min erneut versuchen.";
                return false;
            }
            if (!string.IsNullOrEmpty(pin) && Secret.VerifyPin(pin, storedHash))
            {
                _wrong = 0;
                _lock = FirstLock;
                message = "";
                return true;
            }
            message = "Falsche PIN.";
            // Ein leeres Feld ist kein Rateversuch.
            if (!string.IsNullOrEmpty(pin) && ++_wrong >= Tries)
            {
                _wrong = 0;
                _lockedUntil = _now() + _lock;
                _lock = _lock * 2 > LongestLock ? LongestLock : _lock * 2;
            }
            return false;
        }
    }
}
