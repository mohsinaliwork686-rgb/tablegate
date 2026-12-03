using Tablegate.Core;

namespace Tablegate.Core.Tests;

public class SecretRedactorTests
{
    [Fact]
    public void Replaces_every_secret_wherever_it_appears()
    {
        var redactor = new SecretRedactor(["reader-password-1", "token-abcdef-123456"]);
        Assert.Equal("password [redacted] and [redacted]!", redactor.Redact("password reader-password-1 and token-abcdef-123456!"));
    }

    [Fact]
    public void Longer_secrets_go_first_and_short_or_missing_ones_are_ignored()
    {
        var redactor = new SecretRedactor(["secret", "secret-longer", null, "abc", ""]);
        Assert.Equal(2, redactor.Count);
        Assert.Equal("[redacted]", redactor.Redact("secret-longer"));
        Assert.Equal("abc", redactor.Redact("abc"));
    }
}
