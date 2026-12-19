using System.Numerics;
using Kitopia.Desktop.Features.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class ScenarioExpressionTests
{
    [TestMethod]
    [DataRow("2 + 3 * (4 - 1) / 2", 6.5)]
    [DataRow("10 - 6 - 2", 2d)]
    [DataRow("-7 % 3", -1d)]
    [DataRow("2^3^2", 512d)]
    [DataRow("-2^2 + (-2)^2 + 2^-2", 0.25)]
    [DataRow(".75 + 1.25e+2 - 5E-1", 125.25)]
    [DataRow("max(abs(-5), sqrt(16)) + min(2, 3)", 7d)]
    [DataRow("clamp(pow(2, 4), 2, 10)", 10d)]
    [DataRow("floor(-1.2) + ceil(1.2) + trunc(-1.5)", -1d)]
    [DataRow("round(2.5) + round(1.237, 2)", 3.24)]
    [DataRow("sin(PI / 2) + cos(0) + ln(e)", 3d)]
    [DataRow("log(8, 2) + LOG10(100)", 5d)]
    public void Evaluate_NumericExpression_UsesDoubleAndMathPrecedence(string expression, double expected)
    {
        Assert.AreEqual(typeof(double), ScenarioExpression.Infer(expression));
        Assert.AreEqual(expected, (double)ScenarioExpression.Evaluate(expression, null, null), 1e-12);
    }

    [TestMethod]
    [DataRow("x < y && !(x >= y)", true)]
    [DataRow("x + 1.5 = y", true)]
    [DataRow("(X > Y) == false", true)]
    [DataRow("x != y && y <= 3", false)]
    [DataRow("true || false && false", true)]
    [DataRow("!true != (x == y)", false)]
    public void Evaluate_ComparisonAndLogic_ReturnsBoolean(string expression, bool expected)
    {
        Assert.AreEqual(typeof(bool), ScenarioExpression.Infer(expression));
        Assert.AreEqual(expected, ScenarioExpression.Evaluate(expression, 2, 3.5));
    }

    [TestMethod]
    public void Evaluate_OptionalInputs_RequiresOnlyReferencedNumericValues()
    {
        Assert.AreEqual(4.5, ScenarioExpression.Evaluate(" y / 2 ", null, 9L));
        Assert.AreEqual(5.25, ScenarioExpression.Evaluate("x + y", new BigInteger(5), 0.25m));
        Assert.AreEqual(2d, ScenarioExpression.Evaluate("x", 2f, null));
        foreach (var invalid in new object?[] { null, true, "2", new object() })
            Assert.ThrowsExactly<ArgumentException>(() => ScenarioExpression.Evaluate("x", invalid, null));
        Assert.ThrowsExactly<ArithmeticException>(() => ScenarioExpression.Evaluate("x", double.NaN, null));
        Assert.ThrowsExactly<ArithmeticException>(() => ScenarioExpression.Evaluate("x", double.PositiveInfinity, null));
    }

    [TestMethod]
    public void Evaluate_ShortCircuit_SkipsOnlyRuntimeEvaluation()
    {
        Assert.AreEqual(false, ScenarioExpression.Evaluate("x != 0 && y / x > 1", 0, null));
        Assert.AreEqual(true, ScenarioExpression.Evaluate("x == 0 || sqrt(-1) > 1", 0, null));
        Assert.ThrowsExactly<DivideByZeroException>(() => ScenarioExpression.Evaluate("false || 1 / x > 0", 0, null));
        Assert.AreEqual(typeof(bool), ScenarioExpression.Infer("y / x > 0 && sqrt(x) < 1"));
    }

    [TestMethod]
    [DataRow("1 / x")]
    [DataRow("y % 0")]
    [DataRow("sqrt(-1)")]
    [DataRow("1e300 * 1e300")]
    [DataRow("(-1)^0.5")]
    public void Infer_ArithmeticFailure_DoesNotEvaluatePlaceholders(string expression)
    {
        Assert.AreEqual(typeof(double), ScenarioExpression.Infer(expression));
        Assert.Throws<ArithmeticException>(() => ScenarioExpression.Evaluate(expression, 0, 1));
    }

    [TestMethod]
    public void Infer_FunctionArguments_ChecksTypesButNotRuntimeRanges()
    {
        Assert.AreEqual(typeof(double), ScenarioExpression.Infer("round(x, y)"));
        Assert.AreEqual(typeof(double), ScenarioExpression.Infer("clamp(1, 3, 2)"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ScenarioExpression.Evaluate("round(x, y)", 1, 1.5));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioExpression.Evaluate("clamp(1, 3, 2)", null, null));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" \t")]
    [DataRow("1 2")]
    [DataRow("1.2.3")]
    [DataRow("1e+")]
    [DataRow("1e999")]
    [DataRow("NaN")]
    [DataRow("(x+y")]
    [DataRow("x)")]
    [DataRow("x +")]
    [DataRow("z + 1")]
    [DataRow("2x")]
    [DataRow("x.GetType()")]
    [DataRow("System.Math.Sqrt(4)")]
    [DataRow("x; y")]
    [DataRow("x[0]")]
    [DataRow("min(1)")]
    [DataRow("abs(1, 2)")]
    [DataRow("clamp(1, 2, 3, 4)")]
    [DataRow("foo(1)")]
    [DataRow("sqrt(true)")]
    [DataRow("1 < 2 < 3")]
    [DataRow("1 == true")]
    [DataRow("!1")]
    [DataRow("true + false")]
    [DataRow("x && y")]
    [DataRow("true || 1")]
    [DataRow("false && unknown(1) > 0")]
    public void Infer_InvalidSyntaxOrTypes_RejectsSameGrammarAsEvaluate(string expression)
    {
        Assert.IsNull(ScenarioExpression.Infer(expression));
        Assert.ThrowsExactly<FormatException>(() => ScenarioExpression.Evaluate(expression, 1, 2));
    }

    [TestMethod]
    public void Evaluate_ResourceLimits_BoundsAllRecursivePathsButAllowsFlatChains()
    {
        var flat = string.Concat(Enumerable.Repeat("1+", 2047)) + "1 ";
        Assert.AreEqual(2048d, ScenarioExpression.Evaluate(flat, null, null));
        foreach (var expression in new[]
                 {
                     flat + " ", new string('-', 1024) + "1", new string('(', 512) + "1" + new string(')', 512),
                     string.Concat(Enumerable.Repeat("1^", 512)) + "1",
                     string.Concat(Enumerable.Repeat("abs(", 512)) + "1" + new string(')', 512)
                 })
        {
            Assert.IsNull(ScenarioExpression.Infer(expression));
            Assert.ThrowsExactly<FormatException>(() => ScenarioExpression.Evaluate(expression, null, null));
        }
    }
}
