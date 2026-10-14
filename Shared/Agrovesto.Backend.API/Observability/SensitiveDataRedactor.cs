using System.Text.RegularExpressions;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Best-effort redaction secrets that end up in log property values or
/// health-check descriptions. It does NOT replace the rule "never log
/// secrets"; it is a defence-in-depth net for accidental leakage (e.g.
/// exception messages containing connection-string fragments).
///
/// Contract: any matched secret value is replaced by "***REDACTED***". The
/// redactor must handle "key=value"/"key":"value" styles, Bearer tokens and
/// the well-known sensitive property names below. Tested with fake sentinel
/// secrets in the unit test suite — real secrets are never used.
/// </summary>
public static partial class SensitiveDataRedactor
{
    public const string Mask = "***REDACTED***";

    /// <summary>Property names that are always masked wholesale in logs.</summary>
    public static readonly ISet<string> SensitivePropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "password", "pwd", "passphrase", "secret", "secretkey", "accesskey",
        "authorization", "proxy-authorization", "cookie", "set-cookie",
        "connectionstring", "defaultconnection", "token", "accesstoken",
        "refreshtoken", "idtoken", "apikey", "api-key", "x-api-key",
        "clientsecret", "privatekey", "jwtsigningkey", "vault_secret_id",
        "vault_role_id", "secret_id", "role_id"
    };

    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        var redacted = KeyValueSecretRegex().Replace(value, m =>
            $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}");
        redacted = BearerTokenRegex().Replace(redacted, m => $"Bearer {Mask}");
        return redacted;
    }

    public static bool IsSensitiveName(string? propertyName) =>
        propertyName is not null && SensitivePropertyNames.Contains(propertyName);

    // Matches  password=hunter2 ; "SecretKey": "abc" ;  token = 'xyz'  etc.
    [GeneratedRegex(
        "(?i)\\b(password|pwd|passphrase|secret|secret[_-]?key|access[_-]?key|api[_-]?key|apikey|client[_-]?secret|private[_-]?key|connection[ _]?string|token|bearer)\\b\\s*([:=])\\s*(?:\"[^\"]*\"|'[^']*'|[^\\s;,}{)\\]]+)")]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex("(?i)Bearer\\s+[A-Za-z0-9\\-\\._~\\+/=]{8,}")]
    private static partial Regex BearerTokenRegex();
}
