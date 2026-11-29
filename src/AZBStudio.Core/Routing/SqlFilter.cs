using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AZBStudio.Core.Routing;

/// <summary>
/// Parser and evaluator for the Service Bus SQL filter and action grammar, enough to preview routing
/// locally: comparisons, AND/OR/NOT, IN, LIKE (with ESCAPE), IS [NOT] NULL, EXISTS, arithmetic,
/// sys.* system properties and user.* or bare application properties. Anything else is reported as
/// "can't evaluate locally" rather than guessed.
/// </summary>
public static class SqlFilter
{
    /// <summary>Parses a filter expression; throws <see cref="SqlFilterException"/> on syntax it doesn't support.</summary>
    public static SqlNode Parse(string expression) => new Parser(Tokenize(expression)).ParseFilter();

    /// <summary>Parses a rule action of the form "SET a = expr[, b = expr]" or "REMOVE a".</summary>
    public static IReadOnlyList<SqlAssignment> ParseAction(string action) => new Parser(Tokenize(action)).ParseAction();

    /// <summary>Applies a rule action to a test message (SET and REMOVE on application properties).</summary>
    public static TestMessage ApplyAction(string? action, TestMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(action))
        {
            return message;
        }

        try
        {
            foreach (var assignment in ParseAction(action))
            {
                if (assignment.Property.IsSystem)
                {
                    continue; // System properties can't be set by actions that matter for routing here.
                }

                message = assignment.Value is null
                    ? message with { Properties = message.Properties.Where(p => p.Key != assignment.Property.Name).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) }
                    : message.WithProperty(assignment.Property.Name, new Evaluator(message).Value(assignment.Value));
            }
        }
        catch (SqlFilterException)
        {
            // An action we can't parse leaves the message as it is.
        }

        return message;
    }

    private enum T
    {
        Ident,
        String,
        Number,
        Op,
        LParen,
        RParen,
        Comma,
        End,
    }

    private readonly record struct Token(T Type, string Text);

    private static List<Token> Tokenize(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '\'')
            {
                var sb = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= s.Length)
                    {
                        throw new SqlFilterException("A string literal is not closed.");
                    }

                    if (s[i] == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'')
                        {
                            sb.Append('\'');
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    sb.Append(s[i++]);
                }

                tokens.Add(new Token(T.String, sb.ToString()));
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                var start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || s[i] is 'e' or 'E' || ((s[i] is '+' or '-') && s[i - 1] is 'e' or 'E')))
                {
                    i++;
                }

                tokens.Add(new Token(T.Number, s[start..i]));
            }
            else if (char.IsLetter(c) || c == '_' || c == '[' || c == '$')
            {
                var sb = new StringBuilder();
                while (i < s.Length)
                {
                    if (s[i] == '[')
                    {
                        var close = s.IndexOf(']', i);
                        if (close < 0)
                        {
                            throw new SqlFilterException("A [quoted] name is not closed.");
                        }

                        sb.Append(s, i + 1, close - i - 1);
                        i = close + 1;
                    }
                    else if (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '.' or '$' or '-' && i + 1 < s.Length && char.IsLetterOrDigit(s[i + 1]) && s[i] != '-')
                    {
                        sb.Append(s[i++]);
                    }
                    else
                    {
                        break;
                    }
                }

                tokens.Add(new Token(T.Ident, sb.ToString()));
            }
            else if (c == '(')
            {
                tokens.Add(new Token(T.LParen, "("));
                i++;
            }
            else if (c == ')')
            {
                tokens.Add(new Token(T.RParen, ")"));
                i++;
            }
            else if (c == ',')
            {
                tokens.Add(new Token(T.Comma, ","));
                i++;
            }
            else
            {
                var two = i + 1 < s.Length ? s.Substring(i, 2) : string.Empty;
                if (two is "<>" or "!=" or ">=" or "<=")
                {
                    tokens.Add(new Token(T.Op, two == "!=" ? "<>" : two));
                    i += 2;
                }
                else if (c is '=' or '<' or '>' or '+' or '-' or '*' or '/' or '%' or ';')
                {
                    tokens.Add(new Token(T.Op, c.ToString()));
                    i++;
                }
                else
                {
                    throw new SqlFilterException($"Unexpected character '{c}'.");
                }
            }
        }

        tokens.Add(new Token(T.End, string.Empty));
        return tokens;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _pos;

        private Token Peek => tokens[_pos];

        public SqlNode ParseFilter()
        {
            var node = ParseOr();
            Expect(T.End);
            return node;
        }

        public List<SqlAssignment> ParseAction()
        {
            var list = new List<SqlAssignment>();
            do
            {
                if (IsKeyword("SET"))
                {
                    _pos++;
                    do
                    {
                        var prop = ParseProperty();
                        if (!(Peek.Type == T.Op && Peek.Text == "="))
                        {
                            throw new SqlFilterException("Expected '=' in SET.");
                        }

                        _pos++;
                        list.Add(new SqlAssignment(prop, ParseAdditive()));
                    }
                    while (TryComma());
                }
                else if (IsKeyword("REMOVE"))
                {
                    _pos++;
                    do
                    {
                        list.Add(new SqlAssignment(ParseProperty(), null));
                    }
                    while (TryComma());
                }
                else
                {
                    throw new SqlFilterException("Actions must start with SET or REMOVE.");
                }

                if (Peek.Type == T.Op && Peek.Text == ";")
                {
                    _pos++;
                }
            }
            while (Peek.Type != T.End);

            return list;
        }

        private bool TryComma()
        {
            if (Peek.Type != T.Comma)
            {
                return false;
            }

            _pos++;
            return true;
        }

        private SqlProperty ParseProperty()
        {
            if (Peek.Type != T.Ident)
            {
                throw new SqlFilterException("Expected a property name.");
            }

            return SqlProperty.From(tokens[_pos++].Text);
        }

        private SqlNode ParseOr()
        {
            var left = ParseAnd();
            while (IsKeyword("OR"))
            {
                _pos++;
                left = new SqlNode.OrNode(left, ParseAnd());
            }

            return left;
        }

        private SqlNode ParseAnd()
        {
            var left = ParseNot();
            while (IsKeyword("AND"))
            {
                _pos++;
                left = new SqlNode.AndNode(left, ParseNot());
            }

            return left;
        }

        private SqlNode ParseNot()
        {
            if (IsKeyword("NOT"))
            {
                _pos++;
                return new SqlNode.NotNode(ParseNot());
            }

            return ParsePredicate();
        }

        private SqlNode ParsePredicate()
        {
            if (IsKeyword("EXISTS"))
            {
                _pos++;
                Expect(T.LParen);
                var prop = ParseProperty();
                Expect(T.RParen);
                return new SqlNode.Exists(prop);
            }

            var left = ParseAdditive();

            if (Peek.Type == T.Op && Peek.Text is "=" or "<>" or ">" or "<" or ">=" or "<=")
            {
                var op = tokens[_pos++].Text;
                return new SqlNode.Compare(op, left, ParseAdditive());
            }

            var negate = false;
            if (IsKeyword("NOT"))
            {
                negate = true;
                _pos++;
            }

            if (IsKeyword("IN"))
            {
                _pos++;
                Expect(T.LParen);
                var items = new List<SqlNode> { ParseAdditive() };
                while (TryComma())
                {
                    items.Add(ParseAdditive());
                }

                Expect(T.RParen);
                return new SqlNode.InNode(left, items, negate);
            }

            if (IsKeyword("LIKE"))
            {
                _pos++;
                var pattern = ParseAdditive();
                SqlNode? escape = null;
                if (IsKeyword("ESCAPE"))
                {
                    _pos++;
                    escape = ParseAdditive();
                }

                return new SqlNode.LikeNode(left, pattern, escape, negate);
            }

            if (IsKeyword("IS"))
            {
                _pos++;
                var isNot = false;
                if (IsKeyword("NOT"))
                {
                    isNot = true;
                    _pos++;
                }

                if (!IsKeyword("NULL"))
                {
                    throw new SqlFilterException("Expected NULL after IS.");
                }

                _pos++;
                return new SqlNode.IsNull(left, isNot);
            }

            if (negate)
            {
                throw new SqlFilterException("Expected IN or LIKE after NOT.");
            }

            // A bare boolean term, e.g. "TRUE" or a boolean property.
            return new SqlNode.Truthy(left);
        }

        private SqlNode ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (Peek.Type == T.Op && Peek.Text is "+" or "-")
            {
                var op = tokens[_pos++].Text;
                left = new SqlNode.Arithmetic(op, left, ParseMultiplicative());
            }

            return left;
        }

        private SqlNode ParseMultiplicative()
        {
            var left = ParseUnary();
            while (Peek.Type == T.Op && Peek.Text is "*" or "/" or "%")
            {
                var op = tokens[_pos++].Text;
                left = new SqlNode.Arithmetic(op, left, ParseUnary());
            }

            return left;
        }

        private SqlNode ParseUnary()
        {
            if (Peek.Type == T.Op && Peek.Text is "-" or "+")
            {
                var op = tokens[_pos++].Text;
                var operand = ParseUnary();
                return op == "-" ? new SqlNode.Arithmetic("-", new SqlNode.Literal(0L), operand) : operand;
            }

            return ParsePrimary();
        }

        private SqlNode ParsePrimary()
        {
            var t = Peek;
            switch (t.Type)
            {
                case T.String:
                    _pos++;
                    return new SqlNode.Literal(t.Text);
                case T.Number:
                    _pos++;
                    return new SqlNode.Literal(ParseNumber(t.Text));
                case T.LParen:
                    _pos++;
                    var inner = ParseOr();
                    Expect(T.RParen);
                    return inner;
                case T.Ident:
                    var upper = t.Text.ToUpperInvariant();
                    if (upper is "TRUE" or "FALSE")
                    {
                        _pos++;
                        return new SqlNode.Literal(upper == "TRUE");
                    }

                    if (upper == "NULL")
                    {
                        _pos++;
                        return new SqlNode.Literal(null);
                    }

                    if (tokens[_pos + 1].Type == T.LParen)
                    {
                        throw new SqlFilterException($"The function {t.Text}() can't be evaluated locally.");
                    }

                    _pos++;
                    return new SqlNode.PropertyNode(SqlProperty.From(t.Text));
                default:
                    throw new SqlFilterException(t.Type == T.End ? "The expression ends too early." : $"Unexpected '{t.Text}'.");
            }
        }

        private static object ParseNumber(string text) =>
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                ? (object)l
                : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

        private bool IsKeyword(string keyword) =>
            Peek.Type == T.Ident && string.Equals(Peek.Text, keyword, StringComparison.OrdinalIgnoreCase);

        private void Expect(T type)
        {
            if (Peek.Type != type)
            {
                throw new SqlFilterException(Peek.Type == T.End ? "The expression ends too early." : $"Unexpected '{Peek.Text}'.");
            }

            _pos++;
        }
    }

    /// <summary>Evaluates with SQL three-valued logic: null means unknown, which a filter treats as no match.</summary>
    internal sealed class Evaluator(TestMessage message)
    {
        /// <summary>Why the expression didn't match, for the first failing condition.</summary>
        public string? FailReason { get; private set; }

        public bool? Test(SqlNode node)
        {
            switch (node)
            {
                case SqlNode.OrNode or:
                    {
                        var l = Test(or.Left);
                        if (l == true)
                        {
                            return true;
                        }

                        var reason = FailReason;
                        var r = Test(or.Right);
                        if (r == true)
                        {
                            return true;
                        }

                        FailReason = reason is null ? FailReason : FailReason is null ? reason : $"{reason}, and {FailReason}";
                        return l == false && r == false ? false : null;
                    }

                case SqlNode.AndNode and:
                    {
                        var l = Test(and.Left);
                        if (l == false)
                        {
                            return false;
                        }

                        var r = Test(and.Right);
                        return r == false ? false : l == true && r == true ? true : null;
                    }

                case SqlNode.NotNode not:
                    {
                        var saved = FailReason;
                        var v = Test(not.Inner);
                        FailReason = v == true ? $"NOT ({Describe(not.Inner)}) is false" : saved;
                        return v is null ? null : !v;
                    }

                case SqlNode.Compare cmp:
                    return Record(Compare(cmp), cmp);

                case SqlNode.InNode inList:
                    {
                        var v = Value(inList.Expr);
                        bool? result;
                        if (v is null)
                        {
                            result = null;
                        }
                        else
                        {
                            var hit = inList.Items.Select(Value).Any(i => Equal(v, i) == true);
                            result = inList.Negate ? !hit : hit;
                        }

                        if (result != true)
                        {
                            FailReason ??= v is null
                                ? $"{Describe(inList.Expr)} is not set"
                                : $"{Describe(inList.Expr)} is {Show(v)}, the rule needs {(inList.Negate ? "none of" : "one of")} {string.Join(", ", inList.Items.Select(Describe))}";
                        }

                        return result;
                    }

                case SqlNode.LikeNode like:
                    {
                        var v = Value(like.Expr) as string;
                        var pattern = Value(like.Pattern) as string;
                        var escape = like.Escape is null ? null : Value(like.Escape) as string;
                        bool? result = v is null || pattern is null ? null : LikeMatch(v, pattern, escape) != like.Negate;
                        if (result != true)
                        {
                            FailReason ??= v is null
                                ? $"{Describe(like.Expr)} is not set"
                                : $"{Describe(like.Expr)} is {Show(v)}, which is {(like.Negate ? "like" : "not like")} {Show(pattern)}";
                        }

                        return result;
                    }

                case SqlNode.IsNull isNull:
                    {
                        var v = Value(isNull.Expr);
                        var result = (v is null) != isNull.Negate;
                        if (!result)
                        {
                            FailReason ??= isNull.Negate ? $"{Describe(isNull.Expr)} is not set" : $"{Describe(isNull.Expr)} is set";
                        }

                        return result;
                    }

                case SqlNode.Exists exists:
                    {
                        var result = Lookup(exists.Target, out _);
                        if (!result)
                        {
                            FailReason ??= $"{exists.Target.Display} is not set";
                        }

                        return result;
                    }

                case SqlNode.Truthy truthy:
                    {
                        var v = Value(truthy.Expr);
                        bool? result = v is bool b ? b : null;
                        if (result != true)
                        {
                            FailReason ??= $"{Describe(truthy.Expr)} is not true";
                        }

                        return result;
                    }

                default:
                    throw new SqlFilterException("Unsupported expression.");
            }
        }

        private bool? Record(bool? result, SqlNode.Compare cmp)
        {
            if (result == true)
            {
                return true;
            }

            if (FailReason is null)
            {
                var (propSide, other, op) = cmp.Left is SqlNode.PropertyNode ? (cmp.Left, cmp.Right, cmp.Op) : (cmp.Right, cmp.Left, Flip(cmp.Op));
                var actual = Value(propSide);
                FailReason = actual is null
                    ? $"{Describe(propSide)} is not set"
                    : $"{Describe(propSide)} is {Show(actual)}, the rule needs {Needs(op, other)}";
            }

            return result;
        }

        private string Needs(string op, SqlNode other)
        {
            var text = Describe(other);
            return op switch
            {
                "=" => text,
                "<>" => $"anything but {text}",
                ">" => $"more than {text}",
                ">=" => $"at least {text}",
                "<" => $"less than {text}",
                _ => $"at most {text}",
            };
        }

        private static string Flip(string op) => op switch
        {
            ">" => "<",
            "<" => ">",
            ">=" => "<=",
            "<=" => ">=",
            _ => op,
        };

        private bool? Compare(SqlNode.Compare cmp)
        {
            var l = Value(cmp.Left);
            var r = Value(cmp.Right);
            if (l is null || r is null)
            {
                return null;
            }

            if (cmp.Op is "=" or "<>")
            {
                var eq = Equal(l, r);
                return eq is null ? null : cmp.Op == "=" ? eq : !eq;
            }

            int? order = (ToNumber(l), ToNumber(r)) switch
            {
                ({ } a, { } b) => a.CompareTo(b),
                _ => l is string ls && r is string rs ? string.CompareOrdinal(ls, rs) : null,
            };

            return order is null ? null : cmp.Op switch
            {
                ">" => order > 0,
                ">=" => order >= 0,
                "<" => order < 0,
                _ => order <= 0,
            };
        }

        private static bool? Equal(object? l, object? r)
        {
            if (l is null || r is null)
            {
                return null;
            }

            if (ToNumber(l) is { } a && ToNumber(r) is { } b && l is not string && r is not string)
            {
                return a == b;
            }

            if (l is bool lb && r is bool rb)
            {
                return lb == rb;
            }

            // Service Bus compares strings case-sensitively.
            return string.Equals(Convert.ToString(l, CultureInfo.InvariantCulture), Convert.ToString(r, CultureInfo.InvariantCulture), StringComparison.Ordinal)
                && l.GetType() == r.GetType() || (l is string && r is string && string.Equals((string)l, (string)r, StringComparison.Ordinal));
        }

        public object? Value(SqlNode node) => node switch
        {
            SqlNode.Literal lit => lit.Value,
            SqlNode.PropertyNode prop => Lookup(prop.Name, out var v) ? v : null,
            SqlNode.Arithmetic a => Arith(a),
            _ => Test(node),
        };

        private object? Arith(SqlNode.Arithmetic a)
        {
            var l = Value(a.Left);
            var r = Value(a.Right);
            if (a.Op == "+" && l is string ls && r is string rs)
            {
                return ls + rs;
            }

            if (ToNumber(l) is not { } x || ToNumber(r) is not { } y)
            {
                return null;
            }

            if (l is long or int && r is long or int)
            {
                var (li, ri) = (Convert.ToInt64(l, CultureInfo.InvariantCulture), Convert.ToInt64(r, CultureInfo.InvariantCulture));
                return a.Op switch
                {
                    "+" => li + ri,
                    "-" => li - ri,
                    "*" => li * ri,
                    "/" => ri == 0 ? null : li / ri,
                    _ => ri == 0 ? null : (object)(li % ri),
                };
            }

            return a.Op switch
            {
                "+" => x + y,
                "-" => x - y,
                "*" => x * y,
                "/" => y == 0 ? null : x / y,
                _ => y == 0 ? null : (object)(x % y),
            };
        }

        private bool Lookup(SqlProperty property, out object? value)
        {
            if (property.IsSystem)
            {
                value = message.SystemProperty(property.Name);
                return value is not null;
            }

            return message.Properties.TryGetValue(property.Name, out value) && value is not null;
        }

        private static double? ToNumber(object? v) => v switch
        {
            long l => l,
            int i => i,
            double d => d,
            float f => f,
            decimal m => (double)m,
            _ => null,
        };

        internal static bool LikeMatch(string value, string pattern, string? escape)
        {
            var esc = string.IsNullOrEmpty(escape) ? (char?)null : escape[0];
            var regex = new StringBuilder("^");
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (esc is { } e && c == e && i + 1 < pattern.Length)
                {
                    regex.Append(Regex.Escape(pattern[++i].ToString()));
                }
                else
                {
                    regex.Append(c switch
                    {
                        '%' => ".*",
                        '_' => ".",
                        _ => Regex.Escape(c.ToString()),
                    });
                }
            }

            return Regex.IsMatch(value, regex.Append('$').ToString(), RegexOptions.Singleline, TimeSpan.FromMilliseconds(100));
        }

        private string Describe(SqlNode node) => node switch
        {
            SqlNode.Literal lit => Show(lit.Value),
            SqlNode.PropertyNode prop => prop.Name.Display,
            SqlNode.Arithmetic a => $"{Describe(a.Left)} {a.Op} {Describe(a.Right)}",
            _ => "the condition",
        };

        internal static string Show(object? value) => value switch
        {
            null => "NULL",
            string s => $"'{s}'",
            bool b => b ? "TRUE" : "FALSE",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
    }
}

public sealed class SqlFilterException(string message) : Exception(message)
{
    public SqlFilterException()
        : this("Invalid SQL filter.")
    {
    }

    public SqlFilterException(string message, Exception inner)
        : this(message + " " + inner.Message)
    {
    }
}

/// <summary>A property reference: sys.X (system), user.X or bare X (application).</summary>
public sealed record SqlProperty(string Name, bool IsSystem)
{
    public string Display => IsSystem ? (Name.Equals("Label", StringComparison.OrdinalIgnoreCase) ? "Subject" : Name) : Name;

    public static SqlProperty From(string raw)
    {
        if (raw.StartsWith("sys.", StringComparison.OrdinalIgnoreCase))
        {
            return new SqlProperty(raw[4..], true);
        }

        return raw.StartsWith("user.", StringComparison.OrdinalIgnoreCase)
            ? new SqlProperty(raw[5..], false)
            : new SqlProperty(raw, false);
    }
}

public sealed record SqlAssignment(SqlProperty Property, SqlNode? Value);

public abstract record SqlNode
{
    public sealed record OrNode(SqlNode Left, SqlNode Right) : SqlNode;

    public sealed record AndNode(SqlNode Left, SqlNode Right) : SqlNode;

    public sealed record NotNode(SqlNode Inner) : SqlNode;

    public sealed record Compare(string Op, SqlNode Left, SqlNode Right) : SqlNode;

    public sealed record InNode(SqlNode Expr, IReadOnlyList<SqlNode> Items, bool Negate) : SqlNode;

    public sealed record LikeNode(SqlNode Expr, SqlNode Pattern, SqlNode? Escape, bool Negate) : SqlNode;

    public sealed record IsNull(SqlNode Expr, bool Negate) : SqlNode;

    public sealed record Exists(SqlProperty Target) : SqlNode;

    public sealed record Truthy(SqlNode Expr) : SqlNode;

    public sealed record Arithmetic(string Op, SqlNode Left, SqlNode Right) : SqlNode;

    public sealed record Literal(object? Value) : SqlNode;

    public sealed record PropertyNode(SqlProperty Name) : SqlNode;
}
