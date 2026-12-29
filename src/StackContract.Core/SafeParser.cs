using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace StackContract.Core;

/// <summary>Stops oversized or very deeply nested YAML while it is read, before anything is built from it.</summary>
public sealed class SafeParser : IParser
{
    private readonly IParser _inner;
    private readonly int _maxDepth;
    private readonly int _maxEvents;
    private readonly bool _allowAliases;
    private int _depth;
    private int _events;

    public SafeParser(IParser inner, int maxDepth, int maxEvents, bool allowAliases)
    {
        _inner = inner;
        _maxDepth = maxDepth;
        _maxEvents = maxEvents;
        _allowAliases = allowAliases;
    }

    public ParsingEvent? Current => _inner.Current;

    public bool MoveNext()
    {
        if (!_inner.MoveNext()) return false;

        if (++_events > _maxEvents)
            throw new InvalidOperationException($"YAML exceeds maximum allowed parsing events ({_maxEvents}).");

        var current = _inner.Current;
        if (!_allowAliases && current is AnchorAlias)
            throw new InvalidOperationException("YAML aliases are not allowed in contract files.");

        if (current is not null)
        {
            _depth += current.NestingIncrease;
            if (_depth > _maxDepth)
                throw new InvalidOperationException($"YAML nesting depth exceeds limit ({_maxDepth}).");
        }

        return true;
    }
}
