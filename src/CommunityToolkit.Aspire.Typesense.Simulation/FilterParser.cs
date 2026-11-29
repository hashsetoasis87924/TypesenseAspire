using System.Text;
using System.Text.Json.Nodes;

namespace CommunityToolkit.Aspire.Typesense.Simulation;

/// <summary>
/// Parses and evaluates Typesense <c>filter_by</c> expressions against in-memory JSON documents.
/// Supports <c>:</c>, <c>:=</c>, <c>:!=</c>, <c>:&gt;</c>, <c>:&gt;=</c>, <c>:&lt;</c>, <c>:&lt;=</c>,
/// value lists <c>field:[v1,v2]</c>, numeric ranges <c>field:[a..b]</c>, and the
/// <c>&amp;&amp;</c> / <c>||</c> combinators with parentheses.
/// </summary>
internal sealed class FilterParser
{
    internal interface IFilterNode
    {
        bool Matches(JsonObject document);
    }

    internal sealed record AndNode(IFilterNode Left, IFilterNode Right) : IFilterNode
    {
        public bool Matches(JsonObject document) => Left.Matches(document) && Right.Matches(document);
    }

    internal sealed record OrNode(IFilterNode Left, IFilterNode Right) : IFilterNode
    {
        public bool Matches(JsonObject document) => Left.Matches(document) || Right.Matches(document);
    }

    internal enum ComparisonOperator { Equals, ExactEquals, NotEquals, GreaterThan, GreaterThanOrEqual, LessThan, LessThanOrEqual }

    internal sealed record FieldNode(string Field, ComparisonOperator Operator, string[] Values, bool IsRange, double? RangeMin, double? RangeMax) : IFilterNode
    {
        public bool Matches(JsonObject document)
        {
            if (!document.TryGetPropertyValue(Field, out var value) || value is null)
            {
                return Operator == ComparisonOperator.NotEquals;
            }

            if (IsRange)
            {
                var numeric = AsDouble(value);
                if (numeric is null)
                {
                    return false;
                }

                return (!RangeMin.HasValue || numeric >= RangeMin) && (!RangeMax.HasValue || numeric <= RangeMax);
            }

            if (value is JsonArray array)
            {
                return array.OfType<JsonValue>().Any(item => Values.Any(v => ValueMatches(item, v, Operator)));
            }

            return Values.Any(v => ValueMatches(value, v, Operator));
        }

        private static bool ValueMatches(JsonNode actual, string expected, ComparisonOperator op)
        {
            var actualString = actual is JsonValue jv && jv.TryGetValue<string>(out var jvs)
                ? jvs
                : actual.ToJsonString().Trim('"');

            return op switch
            {
                ComparisonOperator.Equals => string.Equals(actualString, expected.Trim('"'), StringComparison.OrdinalIgnoreCase),
                ComparisonOperator.ExactEquals => string.Equals(actualString, expected.Trim('"'), StringComparison.Ordinal),
                ComparisonOperator.NotEquals => !string.Equals(actualString, expected.Trim('"'), StringComparison.OrdinalIgnoreCase),
                ComparisonOperator.GreaterThan => CompareNumeric(actual, expected) > 0,
                ComparisonOperator.GreaterThanOrEqual => CompareNumeric(actual, expected) >= 0,
                ComparisonOperator.LessThan => CompareNumeric(actual, expected) < 0,
                ComparisonOperator.LessThanOrEqual => CompareNumeric(actual, expected) <= 0,
                _ => false,
            };
        }

        private static int CompareNumeric(JsonNode actual, string expected)
        {
            var left = AsDouble(actual);
            var right = double.Parse(expected, System.Globalization.CultureInfo.InvariantCulture);
            return left.HasValue ? left.Value.CompareTo(right) : -1;
        }

        private static string AsString(JsonNode node) =>
            node is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : node.ToJsonString().Trim('"');

private static double? AsDouble(JsonNode node) => node switch
        {
            JsonValue jv when jv.TryGetValue<double>(out var d) => d,
            JsonValue jv when jv.TryGetValue<long>(out var l) => l,
            JsonValue jv when jv.TryGetValue<string>(out var s) && double.TryParse(s, out var parsed) => parsed,
            _ => null,
        };
    }

    private static double? AsDouble(JsonNode node) => node switch
    {
        JsonValue jv when jv.TryGetValue<double>(out var d) => d,
        JsonValue jv when jv.TryGetValue<long>(out var l) => l,
        _ => null,
    };

    /// <summary>Parses a <c>filter_by</c> expression. Returns <c>null</c> for empty input (no filter).</summary>
    public static IFilterNode? Parse(string? filterBy)
    {
        if (string.IsNullOrWhiteSpace(filterBy))
        {
            return null;
        }

        var tokens = Tokenize(filterBy);
        var position = 0;
        var node = ParseOr(tokens, ref position);
        return node;
    }

    private static IFilterNode ParseOr(List<string> tokens, ref int position)
    {
        var left = ParseAnd(tokens, ref position);
        while (position < tokens.Count && tokens[position] == "||")
        {
            position++;
            var right = ParseAnd(tokens, ref position);
            left = new OrNode(left, right);
        }

        return left;
    }

    private static IFilterNode ParseAnd(List<string> tokens, ref int position)
    {
        var left = ParsePrimary(tokens, ref position);
        while (position < tokens.Count && tokens[position] == "&&")
        {
            position++;
            var right = ParsePrimary(tokens, ref position);
            left = new AndNode(left, right);
        }

        return left;
    }

    private static IFilterNode ParsePrimary(List<string> tokens, ref int position)
    {
        if (position >= tokens.Count)
        {
            throw new FormatException("Unexpected end of filter_by expression.");
        }

        if (tokens[position] == "(")
        {
            position++;
            var inner = ParseOr(tokens, ref position);
            if (position >= tokens.Count || tokens[position] != ")")
            {
                throw new FormatException("Missing closing parenthesis in filter_by expression.");
            }

            position++;
            return inner;
        }

        // field op value (value may be a bracketed list/range). The operator is usually glued to
        // the field name, e.g. "artist:=Queen" — split it here.
        var raw = tokens[position++];
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"^([^:=()]+)(:=|:!=|:>=|:<=|:>|:<|:)(.*)$");
        if (!match.Success)
        {
            throw new FormatException($"Invalid filter expression '{raw}'.");
        }

        var field = match.Groups[1].Value.Trim();
        var opToken = match.Groups[2].Value;
        var valueToken = match.Groups[3].Value.Trim();
        if (valueToken.Length == 0)
        {
            valueToken = position < tokens.Count ? tokens[position++] : throw new FormatException($"Missing value for '{field}{opToken}'.");
        }

        var op = opToken switch
        {
            ":" => ComparisonOperator.Equals,
            ":=" => ComparisonOperator.ExactEquals,
            ":!=" => ComparisonOperator.NotEquals,
            ":>" => ComparisonOperator.GreaterThan,
            ":>=" => ComparisonOperator.GreaterThanOrEqual,
            ":<" => ComparisonOperator.LessThan,
            ":<=" => ComparisonOperator.LessThanOrEqual,
            _ => throw new FormatException($"Unsupported filter operator '{opToken}'."),
        };

        if (valueToken.StartsWith('[') && valueToken.EndsWith(']'))
        {
            var body = valueToken[1..^1];
            if (body.Contains(".."))
            {
                var parts = body.Split("..", 2);
                return new FieldNode(field, ComparisonOperator.GreaterThanOrEqual, [], true,
                    double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
                    double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
            }

            var values = body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new FieldNode(field, op, values, false, null, null);
        }

        return new FieldNode(field, op, [valueToken], false, null, null);
    }

    private static List<string> Tokenize(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var depth = 0;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '`' || (c == '"' && depth == 0))
            {
                quoted = !quoted;
                current.Append(c);
                continue;
            }

            if (!quoted && c == '(') { Flush(); tokens.Add("("); continue; }
            if (!quoted && c == ')') { Flush(); tokens.Add(")"); continue; }

            if (!quoted && depth == 0 && c == '[') { depth = 1; current.Append(c); continue; }
            if (depth == 1 && c == ']') { depth = 0; current.Append(c); continue; }

            if (!quoted && depth == 0 && (StartsAnd(input, i) || StartsOr(input, i)))
            {
                Flush();
                if (StartsAnd(input, i))
                {
                    tokens.Add("&&");
                    i += 1;
                }
                else
                {
                    tokens.Add("||");
                    i += 1;
                }
                continue;
            }

            current.Append(c);
        }

        Flush();
        return tokens;

        void Flush()
        {
            var text = current.ToString().Trim();
            if (text.Length > 0)
            {
                tokens.Add(text);
            }
            current.Clear();
        }

        static bool StartsAnd(string s, int i) =>
            i + 1 < s.Length && s[i] == '&' && s[i + 1] == '&';

        static bool StartsOr(string s, int i) =>
            i + 1 < s.Length && s[i] == '|' && s[i + 1] == '|';
    }
}
