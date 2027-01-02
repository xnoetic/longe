using System.Globalization;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core.AgUi;

internal static partial class GeneratedUiValidator
{
    private static string AsText(object? x) => x switch
    {
        null => "", bool b => b ? "true" : "false", double n => n.ToString("R", CultureInfo.InvariantCulture),
        string s => s, _ => throw new Invalid("此处请使用单个数值或文字。")
    };

    // R-68, S-100. Same operator precedence, column arithmetic and function set as the pinned
    // expression.mjs. The full token sequence and both conditional branches must be valid.
    [GeneratedRegex("""\G(?:\s+|\d+(?:\.\d+)?|"(?:[^"\\]|\\["\\])*"|'(?:[^'\\]|\\['\\])*'|[\p{L}_][\p{L}\p{N}_]*(?:\.[\p{L}\p{N}_]+)*|>=|<=|==|!=|&&|\|\||[-+*/^%()<>,?:])""", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    private sealed class Expression(string text, Func<string, object?> find, Action spend)
    {
        private int position, depth, count;
        private string next = "";
        private string Take()
        {
            string current = next;
            do
            {
                if (position == text.Length) { next = ""; break; }
                var match = Token().Match(text, position);
                Require(match.Success && match.Index == position, "算式含目录外的符号。");
                next = match.Value;
                position += match.Length;
                spend();
                Require(++count <= 1024, "算式过长，请分成几个简单的计算。");
            } while (string.IsNullOrWhiteSpace(next));
            return current;
        }

        internal object? Evaluate()
        {
            Take();
            var result = Parse();
            Require(next.Length == 0, "请检查算式是否缺少运算符或括号不配对。");
            return result;
        }

        private void Expect(string token)
        {
            Require(next == token, "请核对算式的括号、参数和条件分支。");
            Take();
        }
        private static int Level(string op) => op switch
        {
            "||" => 1, "&&" => 2, "==" or "!=" or "<" or "<=" or ">" or ">=" => 3,
            "+" or "-" => 4, "*" or "/" or "%" => 5, "^" => 6, _ => -1
        };

        private object? Parse(int min = 0)
        {
            Require(++depth <= 40, "算式嵌套太深。");
            object? result = Atom();
            while (Level(next) >= min)
            {
                var op = Take();
                result = Binary(op, result, Parse(Level(op) + (op == "^" ? 0 : 1)));
            }
            if (next == "?" && min == 0)
            {
                Take();
                var yes = Parse();
                Expect(":");
                var no = Parse();
                result = Truth(result) ? yes : no;
            }
            depth--;
            return result;
        }

        private object? Atom()
        {
            var t = Take();
            switch (t)
            {
                case "": throw new Invalid("算式缺少值。");
                case "(": var inner = Parse(); Expect(")"); return inner;
                case "+": case "-": return Binary("*", t == "-" ? -1d : 1d, Parse(6));
            }
            if (t[0] is '\'' or '"') return t[1..^1].Replace("\\" + t[0], t[0].ToString()).Replace("\\\\", "\\");
            if (char.IsAsciiDigit(t[0])) return Finite(double.Parse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
            Require(t[0] == '_' || char.IsLetter(t[0]), "请检查算式中的值和运算符。");
            if (next != "(") return t switch { "true" => true, "false" => false, "null" => null, _ => find(t) };
            Take();
            var args = new List<object?>();
            if (next != ")")
            {
                args.Add(Parse());
                while (next == ",") { Take(); args.Add(Parse()); }
            }
            Expect(")");
            return Call(t, args);
        }

        private static double? Finite(double n) => double.IsFinite(n) ? n : null;
        private static bool Truth(object? o) => o is not (null or false or "" or 0d);
        private static double? Number(object? o) => o switch
        {
            double n => n, bool b => b ? 1d : 0d,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => Finite(n),
            _ => null
        };
        private static object? At(object? o, int i) => o is object?[] a ? i < a.Length ? a[i] : null : o;
        private object? Binary(string op, object? left, object? right)
        {
            if (left is not object?[] && right is not object?[]) return Apply(op, left, right);
            int size = Math.Max((left as object?[])?.Length ?? 0, (right as object?[])?.Length ?? 0);
            var results = new object?[size];
            for (int i = 0; i < size; i++) results[i] = Apply(op, At(left, i), At(right, i));
            return results;
        }
        private object? Apply(string op, object? a, object? b)
        {
            spend();
            if (op is "==" or "!=")
            {
                bool equal = Equals(a,b) || (a != null && b != null && AsText(a) == AsText(b));
                return op == "==" ? equal : !equal;
            }
            if (a == null || b == null) return null;
            if (op == "&&") return Truth(a) && Truth(b);
            if (op == "||") return Truth(a) || Truth(b);
            if (op is "<" or "<=" or ">" or ">=")
            {
                int cmp;
                if (a is string first && b is string second) cmp = string.CompareOrdinal(first, second);
                else if (Number(a) is { } m && Number(b) is { } n) cmp = m.CompareTo(n);
                else return false;
                return op switch { "<" => cmp < 0, "<=" => cmp <= 0, ">" => cmp > 0, _ => cmp >= 0 };
            }
            if (Number(a) is not { } x || Number(b) is not { } y) return null;
            return Finite(op switch
            {
                "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, "%" => x % y,
                "^" => Math.Pow(x, y), _ => double.NaN
            });
        }

        private IEnumerable<object?> Flatten(IEnumerable<object?> values, int levels = 3)
        {
            foreach (var item in values)
            {
                spend();
                if (item is object?[] children && levels > 0)
                    foreach (var nested in Flatten(children, levels - 1)) yield return nested;
                else yield return item;
            }
        }
        private object? Call(string name, List<object?> args)
        {
            Require(name switch
            {
                "if" => args.Count == 3,
                "round" or "fix" => args.Count is 1 or 2,
                "sqrt" or "abs" or "floor" or "ceil" or "first" or "last" => args.Count == 1,
                "count" or "sum" or "avg" or "min" or "max" => args.Count > 0,
                _ => throw new Invalid("算式中有目录外的函数。")
            }, "算式中函数的参数个数不对。");
            var a = args[0];
            switch (name)
            {
                case "if": return Truth(a) ? args[1] : args[2];
                case "first": return a is object?[] first ? first.FirstOrDefault() : a;
                case "last": return a is object?[] last ? last.LastOrDefault() : a;
                case "count": return (double)Flatten(args).Count(x => x is not (false or null or ""));
                case "sum": case "avg": case "min": case "max":
                    var values = Flatten(args).Select(Number).OfType<double>().ToArray();
                    if (values.Length == 0) return name == "sum" ? 0d : null;
                    return Finite(name switch { "sum" => values.Sum(), "avg" => values.Average(), "min" => values.Min(), _ => values.Max() });
            }
            if (Number(a) is not { } n) return null;
            switch (name)
            {
                case "sqrt": return Finite(Math.Sqrt(n));
                case "abs": return Math.Abs(n);
                case "ceil": return Math.Ceiling(n);
                case "floor": return Math.Floor(n);
            }
            double? digits = args.Count == 2 ? Number(args[1]) : name == "fix" ? 2 : 0;
            if (digits is not (>= 0 and <= 100) || !double.IsInteger(digits.Value)) return null;
            if (name == "fix") return n.ToString("N" + (int)digits.Value, CultureInfo.InvariantCulture);
            var factor = Math.Pow(10, digits.Value);
            return Finite(Math.Floor(n * factor + .5) / factor);
        }
    }
}
