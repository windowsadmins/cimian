using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Cimian.Core.Services;

/// <summary>
/// Variables in a pkgsinfo. A top-level <c>variables</c> mapping defines them, and
/// <c>${{ name }}</c> in any value of the same file, scripts included, is replaced.
/// <para>
/// The repository tools do this when they read the file, so catalogs hold the final
/// values and clients never see a variable. A file with no <c>variables</c> key is read
/// unchanged, because its scripts may use <c>${{ }}</c> for something else.
/// </para>
/// </summary>
public static partial class PkgsInfoVariables
{
    public const string Key = "variables";

    [GeneratedRegex(@"\$\{\{(.*?)\}\}")]
    private static partial Regex Reference();

    /// <summary>
    /// A YAML parser over the file with every variable replaced. Reading it throws
    /// <see cref="InvalidDataException"/> for a variable the file does not define.
    /// </summary>
    public static IParser CreateParser(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        return ReadVariables(yaml) is { } variables ? new ExpandingParser(parser, variables) : parser;
    }

    private static Dictionary<string, YamlScalarNode>? ReadVariables(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root ||
            !root.Children.TryGetValue(new YamlScalarNode(Key), out var node))
        {
            return null;
        }

        if (node is not YamlMappingNode mapping)
            throw new InvalidDataException($"{Key} must be a list of name: value pairs");

        var variables = new Dictionary<string, YamlScalarNode>(StringComparer.Ordinal);
        foreach (var (name, value) in mapping.Children)
        {
            if (name is not YamlScalarNode { Value: { Length: > 0 } key } || value is not YamlScalarNode scalar)
                throw new InvalidDataException($"{Key}: {name} must be a single value");
            if (Reference().IsMatch(scalar.Value ?? string.Empty))
                throw new InvalidDataException($"{Key}: {key} cannot use another variable");
            variables[key] = scalar;
        }

        return variables;
    }

    private sealed class ExpandingParser(IParser inner, Dictionary<string, YamlScalarNode> variables) : IParser
    {
        public ParsingEvent? Current { get; private set; }

        public bool MoveNext()
        {
            var moved = inner.MoveNext();
            Current = inner.Current is Scalar scalar ? Expand(scalar) : inner.Current;
            return moved;
        }

        private Scalar Expand(Scalar scalar)
        {
            var matches = Reference().Matches(scalar.Value);
            if (matches.Count == 0)
                return scalar;

            // A value that is only a variable takes over how the variable was written, so
            // a quoted "1.10" stays text and a plain 600 stays a number. Mixed with other
            // characters it is always text.
            var whole = matches.Count == 1 && matches[0].Length == scalar.Value.Length;
            var style = scalar.Style != ScalarStyle.Plain ? scalar.Style
                : whole ? Lookup(matches[0]).Style
                : ScalarStyle.DoubleQuoted;
            var value = Reference().Replace(scalar.Value, match => Lookup(match).Value ?? string.Empty);

            return new Scalar(scalar.Anchor, scalar.Tag, value, style, style == ScalarStyle.Plain,
                style != ScalarStyle.Plain, scalar.Start, scalar.End);
        }

        private YamlScalarNode Lookup(Match match) =>
            variables.TryGetValue(match.Groups[1].Value.Trim(), out var value)
                ? value
                : throw new InvalidDataException($"{match.Value} is not defined under {Key}");
    }
}
