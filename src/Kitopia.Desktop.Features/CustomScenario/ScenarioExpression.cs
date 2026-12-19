using System.Globalization;
using System.Numerics;

namespace Kitopia.Desktop.Features.CustomScenario;

internal static class ScenarioExpression
{
    internal static object Evaluate(string expression, object? x, object? y) =>
        new Parser(expression, x, y).Parse(true);

    internal static Type? Infer(string expression)
    {
        try
        {
            return new Parser(expression, null, null).Parse(false) is bool ? typeof(bool) : typeof(double);
        }
        catch (FormatException) { return null; }
    }

    private sealed class Parser(string text, object? x, object? y)
    {
        private const int Power = 7;
        private int _position;
        private string _token = "";

        internal object Parse(bool evaluate)
        {
            if (text is not { Length: > 0 and <= 4096 }) throw new FormatException();
            Advance();
            var result = Read(1, 0, evaluate);
            if (_token.Length != 0) throw new FormatException();
            return result;
        }

        // Inference and skipped logical operands still parse and type-check every token.
        private object Read(int minimum, int depth, bool evaluate)
        {
            if (depth > 64) throw new FormatException();
            var left = Operand(depth, evaluate);
            while (true)
            {
                var op = _token;
                var precedence = op switch
                {
                    "||" => 1,
                    "&&" => 2,
                    "=" or "==" or "!=" => 3,
                    "<" or "<=" or ">" or ">=" => 4,
                    "+" or "-" => 5,
                    "*" or "/" or "%" => 6,
                    "^" => Power,
                    _ => 0
                };
                if (precedence < minimum) return left;
                Advance();
                var skip = op == "&&" && left is false || op == "||" && left is true;
                // Only exponentiation associates to the right; flat chains use the loop.
                var right = Read(op == "^" ? precedence : precedence + 1, depth + 1, evaluate && !skip);
                left = Binary(op, left, right, evaluate);
            }
        }

        private object Operand(int depth, bool evaluate)
        {
            var token = _token;
            Advance();
            switch (token)
            {
                case "(":
                    var inner = Read(1, depth + 1, evaluate);
                    Expect(")");
                    return inner;
                case "+" or "-":
                    var number = Number(Read(Power, depth + 1, evaluate));
                    return token == "-" ? -number : number;
                case "!":
                    return Read(Power, depth + 1, evaluate) is bool flag ? !flag : throw new FormatException();
                case "x" or "y":
                    if (!evaluate) return 0d;
                    var value = token == "x" ? x : y;
                    return Finite(value switch
                    {
                        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal =>
                            Convert.ToDouble(value, CultureInfo.InvariantCulture),
                        BigInteger integer => (double)integer,
                        _ => throw new ArgumentException(null, token)
                    });
                case "true" or "false": return token == "true";
                case "pi": return Math.PI;
                case "e": return Math.E;
            }

            if (_token == "(" && token.Length > 0 && char.IsAsciiLetter(token[0]))
                return Function(token, depth + 1, evaluate);
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var literal) ||
                !double.IsFinite(literal)) throw new FormatException();
            return literal;
        }

        private static object Binary(string op, object left, object right, bool evaluate)
        {
            if (left is bool a && right is bool b)
                return op switch
                {
                    "&&" => a && b,
                    "||" => a || b,
                    "=" or "==" => a == b,
                    "!=" => a != b,
                    _ => throw new FormatException()
                };

            var l = Number(left);
            var r = Number(right);
            return op switch
            {
                "=" or "==" => l == r,
                "!=" => l != r,
                "<" => l < r,
                "<=" => l <= r,
                ">" => l > r,
                ">=" => l >= r,
                "&&" or "||" => throw new FormatException(),
                _ when !evaluate => 0d,
                "+" => Finite(l + r),
                "-" => Finite(l - r),
                "*" => Finite(l * r),
                "/" or "%" when r == 0 => throw new DivideByZeroException(),
                "/" => Finite(l / r),
                "%" => Finite(l % r),
                "^" => Finite(Math.Pow(l, r)),
                _ => throw new FormatException()
            };
        }

        private double Function(string name, int depth, bool evaluate)
        {
            Advance(); // Opening parenthesis
            var first = Number(Read(1, depth, evaluate));
            if (_token == ")")
            {
                Advance();
                Func<double, double> unary = name switch
                {
                    "abs" => Math.Abs,
                    "sqrt" => Math.Sqrt,
                    "floor" => Math.Floor,
                    "ceil" or "ceiling" => Math.Ceiling,
                    "round" => Math.Round,
                    "trunc" or "truncate" => Math.Truncate,
                    "sign" => static value => Math.Sign(value),
                    "sin" => Math.Sin,
                    "cos" => Math.Cos,
                    "tan" => Math.Tan,
                    "asin" => Math.Asin,
                    "acos" => Math.Acos,
                    "atan" => Math.Atan,
                    "exp" => Math.Exp,
                    "ln" or "log" => Math.Log,
                    "log10" => Math.Log10,
                    _ => throw new FormatException()
                };
                return evaluate ? Finite(unary(first)) : 0d;
            }

            Expect(",");
            var second = Number(Read(1, depth, evaluate));
            if (name == "clamp")
            {
                Expect(",");
                var third = Number(Read(1, depth, evaluate));
                Expect(")");
                return evaluate ? Math.Clamp(first, second, third) : 0d;
            }

            Expect(")");
            Func<double, double, double> binary = name switch
            {
                "min" => Math.Min,
                "max" => Math.Max,
                "pow" => Math.Pow,
                "atan2" => Math.Atan2,
                "log" => Math.Log,
                "round" => static (value, digits) => digits is >= 0 and <= 15 && double.IsInteger(digits)
                    ? Math.Round(value, (int)digits) : throw new ArgumentOutOfRangeException(nameof(digits)),
                _ => throw new FormatException()
            };
            return evaluate ? Finite(binary(first, second)) : 0d;
        }

        private static double Number(object value) => value is double number ? number : throw new FormatException();

        private static double Finite(double value) => double.IsFinite(value) ? value : throw new ArithmeticException();

        private void Expect(string token)
        {
            if (_token != token) throw new FormatException();
            Advance();
        }

        private void Advance()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position])) _position++;
            if (_position == text.Length)
            {
                _token = "";
                return;
            }

            var start = _position;
            var c = text[_position++];
            if (char.IsAsciiLetter(c))
            {
                while (_position < text.Length && char.IsAsciiLetterOrDigit(text[_position])) _position++;
                _token = text[start.._position].ToLowerInvariant();
                return;
            }

            if (char.IsAsciiDigit(c) || c == '.')
            {
                while (_position < text.Length && (char.IsAsciiDigit(text[_position]) || text[_position] == '.')) _position++;
                if (_position < text.Length && text[_position] is 'e' or 'E')
                {
                    _position++;
                    if (_position < text.Length && text[_position] is '+' or '-') _position++;
                    while (_position < text.Length && char.IsAsciiDigit(text[_position])) _position++;
                }
            }
            else if (_position < text.Length && text.AsSpan(start, 2) is "&&" or "||" or "==" or "!=" or "<=" or ">=")
                _position++;
            _token = text[start.._position];
        }
    }
}
