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
/// values and clients never see a variable. A file with neither a <c>variables</c> nor a
/// <c>template</c> key is read unchanged, because its scripts may use <c>${{ }}</c> for
/// something else.
/// </para>
/// <para>
/// A file with a <c>template</c> key starts from <c>templates/&lt;name&gt;.yaml</c>, so many
/// packages share one definition. Each key the file has replaces the template's, and its
/// variables are added to the template's.
/// </para>
/// <para>
/// Values are only ever copied as text. Nothing evaluates them, and a value is never searched
/// for another reference.
/// </para>
/// </summary>
public static partial class PkgsInfoVariables
{
    public const string Key = "variables";
    public const string TemplateKey = "template";
    public const string TemplateFolder = "templates";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*$")]
    private static partial Regex TemplateName();

    [GeneratedRegex(@"\$\{\{(.*?)\}\}")]
    private static partial Regex Reference();

    /// <summary>
    /// A YAML parser over the file with its template applied and every variable replaced.
    /// <paramref name="readTemplate"/> returns the text of <c>templates/&lt;name&gt;.yaml</c>,
    /// or null when there is none. Reading throws <see cref="InvalidDataException"/> for a
    /// variable that is not defined, a reference that is not closed, or a template that
    /// cannot be used.
    /// </summary>
    public static IParser CreateParser(string yaml, Func<string, string?>? readTemplate = null)
    {
        var root = ReadRoot(yaml);
        if (root != null && root.Children.ContainsKey(new YamlScalarNode(TemplateKey)))
        {
            var (merged, own, values) = ApplyTemplate(root, readTemplate);
            var expanding = new ExpandingParser(new NodeParser(merged), values);
            return new CheckedParser(expanding, () =>
            {
                if (own.FirstOrDefault(name => !expanding.Used.Contains(name)) is { } unused)
                    throw new InvalidDataException($"{Key}: {unused} is not used by the template or this file");
            });
        }

        var parser = new Parser(new StringReader(yaml));
        return root != null && ReadVariables(root) is { } variables ? new ExpandingParser(parser, variables) : parser;
    }

    /// <summary>A reader of the templates in the repository at <paramref name="repoPath"/>.</summary>
    public static Func<string, string?> TemplatesIn(string repoPath) => name =>
    {
        var path = Path.Combine(repoPath, TemplateFolder, name + ".yaml");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    };

    private static YamlMappingNode? ReadRoot(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
    }

    // The template with the file's own keys over it, the names of the variables the file
    // itself set, and the values of all of them.
    private static (YamlMappingNode Merged, List<string> Own, Dictionary<string, YamlScalarNode> Values) ApplyTemplate(
        YamlMappingNode file, Func<string, string?>? readTemplate)
    {
        var templateKey = new YamlScalarNode(TemplateKey);
        var variablesKey = new YamlScalarNode(Key);

        if (file.Children[templateKey] is not YamlScalarNode { Value: { } name } || !TemplateName().IsMatch(name))
            throw new InvalidDataException($"{TemplateKey} must be the name of a file in {TemplateFolder}, without folder or extension");

        var text = readTemplate?.Invoke(name)
            ?? throw new InvalidDataException($"{TemplateKey}: {TemplateFolder}/{name}.yaml was not found");
        var template = ReadRoot(text)
            ?? throw new InvalidDataException($"{TemplateFolder}/{name}.yaml is not a YAML mapping");
        if (template.Children.ContainsKey(templateKey))
            throw new InvalidDataException($"{TemplateFolder}/{name}.yaml cannot use another template");

        var values = ReadVariables(template) ?? new Dictionary<string, YamlScalarNode>(StringComparer.Ordinal);
        var own = ReadVariables(file) ?? new Dictionary<string, YamlScalarNode>(StringComparer.Ordinal);
        foreach (var (variable, value) in own)
            values[variable] = value;

        var merged = new YamlMappingNode();
        foreach (var (key, value) in template.Children)
        {
            if (!key.Equals(variablesKey))
                merged.Children[key] = value;
        }
        foreach (var (key, value) in file.Children)
        {
            if (!key.Equals(variablesKey) && !key.Equals(templateKey))
                merged.Children[key] = value;
        }

        return (merged, own.Keys.ToList(), values);
    }

    private static Dictionary<string, YamlScalarNode>? ReadVariables(YamlMappingNode root)
    {
        if (!root.Children.TryGetValue(new YamlScalarNode(Key), out var node))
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
            var content = scalar.Value ?? string.Empty;
            if (content.Contains("${{", StringComparison.Ordinal))
                throw new InvalidDataException($"{Key}: {key} cannot use another variable");
            // Inside a PowerShell string this runs what follows it, so a value may not hold it.
            if (content.Contains("$(", StringComparison.Ordinal))
                throw new InvalidDataException($"{Key}: {key} cannot contain $( which PowerShell would run");
            variables[key] = scalar;
        }

        return variables;
    }

    // The events of a mapping that was put together in memory, keeping how each value was written.
    private sealed class NodeParser(YamlMappingNode root) : IParser
    {
        private readonly IEnumerator<ParsingEvent> _events = Document(root).GetEnumerator();

        public ParsingEvent? Current => _events.Current;

        public bool MoveNext() => _events.MoveNext();

        private static IEnumerable<ParsingEvent> Document(YamlMappingNode root)
        {
            yield return new StreamStart();
            yield return new DocumentStart();
            foreach (var e in Node(root))
                yield return e;
            yield return new DocumentEnd(true);
            yield return new StreamEnd();
        }

        private static IEnumerable<ParsingEvent> Node(YamlNode node)
        {
            switch (node)
            {
                case YamlScalarNode scalar:
                    var plain = scalar.Style is ScalarStyle.Plain or ScalarStyle.Any;
                    yield return new Scalar(AnchorName.Empty, scalar.Tag, scalar.Value ?? string.Empty, scalar.Style, plain, !plain);
                    break;
                case YamlSequenceNode sequence:
                    yield return new SequenceStart(AnchorName.Empty, sequence.Tag, sequence.Tag.IsEmpty, SequenceStyle.Any);
                    foreach (var child in sequence.Children)
                        foreach (var e in Node(child))
                            yield return e;
                    yield return new SequenceEnd();
                    break;
                case YamlMappingNode mapping:
                    yield return new MappingStart(AnchorName.Empty, mapping.Tag, mapping.Tag.IsEmpty, MappingStyle.Any);
                    foreach (var (key, value) in mapping.Children)
                    {
                        foreach (var e in Node(key))
                            yield return e;
                        foreach (var e in Node(value))
                            yield return e;
                    }
                    yield return new MappingEnd();
                    break;
            }
        }
    }

    // Runs a check once the whole document has been read.
    private sealed class CheckedParser(IParser inner, Action atEnd) : IParser
    {
        public ParsingEvent? Current => inner.Current;

        public bool MoveNext()
        {
            var moved = inner.MoveNext();
            if (inner.Current is DocumentEnd)
                atEnd();
            return moved;
        }
    }

    private sealed class ExpandingParser(IParser inner, Dictionary<string, YamlScalarNode> variables) : IParser
    {
        public ParsingEvent? Current { get; private set; }

        public HashSet<string> Used { get; } = new(StringComparer.Ordinal);

        public bool MoveNext()
        {
            var moved = inner.MoveNext();
            Current = inner.Current is Scalar scalar ? Expand(scalar) : inner.Current;
            return moved;
        }

        private Scalar Expand(Scalar scalar)
        {
            var matches = Reference().Matches(scalar.Value);
            // An opening that no reference took up would reach the client unfilled.
            if (matches.Count != Openings(scalar.Value))
                throw new InvalidDataException("A ${{ is not closed with }} on the same line");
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

        private static int Openings(string text)
        {
            var count = 0;
            for (var at = text.IndexOf("${{", StringComparison.Ordinal); at >= 0; at = text.IndexOf("${{", at + 3, StringComparison.Ordinal))
                count++;
            return count;
        }

        private YamlScalarNode Lookup(Match match)
        {
            var name = match.Groups[1].Value.Trim();
            if (!variables.TryGetValue(name, out var value))
                throw new InvalidDataException($"{match.Value} is not defined under {Key}");
            Used.Add(name);
            return value;
        }
    }
}
