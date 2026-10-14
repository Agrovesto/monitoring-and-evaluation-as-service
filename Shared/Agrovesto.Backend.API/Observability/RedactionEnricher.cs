using Serilog.Core;
using Serilog.Events;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Defence-in-depth Serilog enricher that replaces sensitive-LOOKING string
/// property values with the redaction mask. Well-known sensitive property
/// names are masked wholesale; other string values get pattern-based
/// redaction (connection strings, tokens, authorization headers).
/// </summary>
public sealed class RedactionEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        List<KeyValuePair<string, LogEventProperty>>? replacements = null;

        foreach (var property in logEvent.Properties)
        {
            if (property.Value is not ScalarValue { Value: string text })
            {
                if (SensitiveDataRedactor.IsSensitiveName(property.Key))
                    (replacements ??= []).Add(new KeyValuePair<string, LogEventProperty>(
                        property.Key, new LogEventProperty(property.Key,
                            new ScalarValue(SensitiveDataRedactor.Mask))));
                continue;
            }

            if (SensitiveDataRedactor.IsSensitiveName(property.Key))
            {
                (replacements ??= []).Add(new KeyValuePair<string, LogEventProperty>(
                    property.Key, new LogEventProperty(property.Key, new ScalarValue(SensitiveDataRedactor.Mask))));
                continue;
            }

            var redacted = SensitiveDataRedactor.Redact(text);
            if (!ReferenceEquals(redacted, text) && !string.Equals(redacted, text, StringComparison.Ordinal))
            {
                (replacements ??= []).Add(new KeyValuePair<string, LogEventProperty>(
                    property.Key, new LogEventProperty(property.Key, new ScalarValue(redacted))));
            }
        }

        if (replacements is null)
            return;

        foreach (var (name, replacement) in replacements)
        {
            logEvent.RemovePropertyIfPresent(name);
            logEvent.AddPropertyIfAbsent(replacement);
        }
    }
}
