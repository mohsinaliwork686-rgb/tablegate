namespace Tablegate.Core;

/// <summary>
/// The last net under every answer: replaces the configured passwords and token with [redacted]
/// wherever they appear. Nothing should ever put them in an answer; this makes sure.
/// </summary>
public sealed class SecretRedactor
{
    public const string Mask = "[redacted]";

    private readonly string[] _secrets;

    public SecretRedactor(IEnumerable<string?> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);

        // Longest first, so a secret that contains another is replaced whole. Very short values would
        // redact ordinary words, so they aren't accepted as secrets at all.
        _secrets = [.. secrets.OfType<string>().Where(s => s.Length >= 6).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length)];
    }

    public int Count => _secrets.Length;

    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }

        return text;
    }
}
