using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;
using Agrovesto.Backend.Infrastructure.Logic.Services.MandE;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Formula;

/// <summary>
/// The formula engine is the riskiest piece of M&E: it turns user-authored text into
/// evaluated numbers. These tests pin both the validation contract (what users may save)
/// and the evaluation contract (what numbers come back).
/// </summary>
public sealed class MandEFormulaEngineTests
{
    private readonly MandEFormulaEngine _engine = new();

    private static MandEDataFieldDefinition Field(string key, bool computed = false, string? formula = null)
        => new()
        {
            Key = key,
            Name = key,
            Label = key,
            Type = "number",
            IsComputed = computed,
            Formula = formula
        };

    // ---- Evaluate -------------------------------------------------------------------

    [Fact]
    public void Evaluate_SubstitutesKeys_AndEvaluatesArithmetic()
    {
        var values = new Dictionary<string, decimal> { ["price"] = 250m, ["unit"] = 4m };

        var result = _engine.Evaluate("price * unit", values);

        Assert.Equal(1000m, result);
    }

    [Fact]
    public void Evaluate_SupportsParenthesesAndPrecedence()
    {
        var values = new Dictionary<string, decimal> { ["a"] = 2m, ["b"] = 3m, ["c"] = 4m };

        Assert.Equal(14m, _engine.Evaluate("a + b * c", values));
        Assert.Equal(20m, _engine.Evaluate("(a + b) * c", values));
    }

    [Fact]
    public void Evaluate_HandlesDecimalPrecision()
    {
        var values = new Dictionary<string, decimal> { ["rate"] = 0.075m, ["principal"] = 10000m };

        Assert.Equal(750m, _engine.Evaluate("rate * principal", values));
    }

    [Fact]
    public void Evaluate_UsesInvariantCulture_ForDecimalSeparator()
    {
        // A comma-based culture must not turn 1.5 into 15.
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var result = _engine.Evaluate("1.5 * amount", new Dictionary<string, decimal> { ["amount"] = 2m });

            Assert.Equal(3m, result);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Evaluate_KeyNamesDoNotPartiallyReplaceLongerKeys()
    {
        // 'rate' must not be substituted inside 'rate_override'.
        var values = new Dictionary<string, decimal>
        {
            ["rate"] = 2m,
            ["rate_override"] = 10m
        };

        Assert.Equal(20m, _engine.Evaluate("rate * rate_override", values));
    }

    [Fact]
    public void Evaluate_ChainedFormulas_AreSupportedByCallerProvidedValues()
    {
        var values = new Dictionary<string, decimal> { ["price"] = 10m, ["qty"] = 3m };
        var subtotal = _engine.Evaluate("price * qty", values);

        values["subtotal"] = subtotal;
        var total = _engine.Evaluate("subtotal * 1.05", values);

        Assert.Equal(31.5m, total);
    }

    [Theory]
    [InlineData("price * ")]
    [InlineData("(price * qty")]
    [InlineData("price ** qty")]
    public void Evaluate_ThrowsOnMalformedExpression(string formula)
    {
        var values = new Dictionary<string, decimal> { ["price"] = 1m, ["qty"] = 2m };

        Assert.ThrowsAny<Exception>(() => _engine.Evaluate(formula, values));
    }

    [Fact]
    public void Evaluate_ThrowsWhenFormulaReferencesUnknownKey()
    {
        // The caller (manager) validates first, but the engine must not silently produce NaN.
        Assert.ThrowsAny<Exception>(() => _engine.Evaluate("unknown * 2", new Dictionary<string, decimal>()));
    }

    // ---- Validate -------------------------------------------------------------------

    [Fact]
    public void Validate_AcceptsFormulaThatReferencesExistingFields()
    {
        var fields = new[] { Field("price"), Field("unit"), Field("total", computed: true) };

        var exception = Record.Exception(() => _engine.Validate("price * unit", "total", fields));

        Assert.Null(exception);
    }

    [Fact]
    public void Validate_RejectsSelfReference()
    {
        var fields = new[] { Field("price"), Field("total", computed: true) };

        var exception = Assert.Throws<InvalidOperationException>(
            () => _engine.Validate("total * 2", "total", fields));

        Assert.Contains("itself", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsUnknownField()
    {
        var fields = new[] { Field("price"), Field("total", computed: true) };

        var exception = Assert.Throws<InvalidOperationException>(
            () => _engine.Validate("price * mystery", "total", fields));

        Assert.Contains("mystery", exception.Message);
    }

    [Fact]
    public void Validate_RejectsCircularDependency()
    {
        // a -> b, b -> a (already stored), then a new formula for c that closes the loop is fine;
        // closing a -> b when b -> a exists must fail.
        var fields = new[]
        {
            Field("a", computed: true, formula: "b + 1"),
            Field("b", computed: true, formula: "a + 1")
        };

        var exception = Assert.Throws<InvalidOperationException>(
            () => _engine.Validate("a + 1", "b", fields));

        Assert.Contains("Circular", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_AcceptsDiamondDependencies()
    {
        // d depends on b and c; b and c both depend on a. This is legal and must not be
        // reported as circular (regression: the old DFS flagged the shared 'a' node).
        var fields = new[]
        {
            Field("a", computed: true, formula: "1 + 1"),
            Field("b", computed: true, formula: "a * 2"),
            Field("c", computed: true, formula: "a * 3"),
            Field("d", computed: true, formula: "b + c")
        };

        var exception = Record.Exception(() => _engine.Validate("b + c", "d", fields));

        Assert.Null(exception);
    }

    [Fact]
    public void Validate_IsCaseInsensitiveForFieldKeys()
    {
        var fields = new[] { Field("Price"), Field("Total", computed: true) };

        var exception = Record.Exception(() => _engine.Validate("price * 2", "total", fields));

        Assert.Null(exception);
    }

    [Fact]
    public void Validate_IgnoresNumericLiterals()
    {
        var fields = new[] { Field("price"), Field("total", computed: true) };

        var exception = Record.Exception(() => _engine.Validate("price * 1.5", "total", fields));

        Assert.Null(exception);
    }
}
