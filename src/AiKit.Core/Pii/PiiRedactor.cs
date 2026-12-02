using System.Text;
using System.Text.RegularExpressions;

namespace AiKit.Core.Pii;

public interface IPiiRedactor
{
    /// <summary>Cria uma sessão: o mesmo valor recebe sempre o mesmo marcador dentro da sessão.</summary>
    PiiSession CreateSession();
}

/// <summary>
/// Detecta dados pessoais brasileiros comuns em sistemas de saúde: e-mail, CNS (cartão SUS),
/// CPF (com validação de dígito), telefone e CEP. Nomes não são detectados por regex:
/// use <see cref="PiiSession.AddTerm"/> com o nome do paciente que o seu sistema já conhece.
/// </summary>
public sealed class BrazilianPiiRedactor : IPiiRedactor
{
    private readonly List<PiiRule> _rules;

    public BrazilianPiiRedactor(PiiOptions? options = null)
    {
        _rules =
        [
            new("EMAIL", new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.Compiled)),
            new("CNS", new Regex(@"(?<!\d)[1-27-9]\d{2}[ .]?\d{4}[ .]?\d{4}[ .]?\d{4}(?!\d)", RegexOptions.Compiled), DocumentValidators.IsValidCns),
            new("CPF", new Regex(@"(?<!\d)\d{3}\.?\d{3}\.?\d{3}-?\d{2}(?!\d)", RegexOptions.Compiled), DocumentValidators.IsValidCpf),
            new("TELEFONE", new Regex(@"(?<!\d)(?:\+?55[\s-]?)?(?:\(\d{2}\)\s?|\d{2}[\s-]?)9?\d{4}[\s-]?\d{4}(?!\d)", RegexOptions.Compiled)),
            new("CEP", new Regex(@"(?<!\d)\d{5}-\d{3}(?!\d)", RegexOptions.Compiled)),
        ];

        if (options?.ExtraPatterns is { Count: > 0 } extra)
            foreach (var (type, pattern) in extra)
                _rules.Add(new(type.ToUpperInvariant(), new Regex(pattern, RegexOptions.Compiled)));
    }

    public PiiSession CreateSession() => new(_rules);
}

internal sealed record PiiRule(string Type, Regex Regex, Func<string, bool>? Validator = null);

/// <summary>Estado de uma conversa: mapeia marcador -> valor original.</summary>
public sealed class PiiSession
{
    private readonly IReadOnlyList<PiiRule> _rules;
    private readonly List<(Regex Regex, string Type)> _terms = [];
    private readonly Dictionary<string, string> _valueToPlaceholder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _placeholderToValue = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);

    internal PiiSession(IReadOnlyList<PiiRule> rules) => _rules = rules;

    public bool HasPii => _placeholderToValue.Count > 0;

    /// <summary>Marcador → valor original (ex.: "[CPF_1]" → "529.982.247-25"). Útil para a UI destacar o que foi mascarado.</summary>
    public IReadOnlyDictionary<string, string> Placeholders => _placeholderToValue;

    public IReadOnlyCollection<string> DetectedTypes =>
        _placeholderToValue.Keys.Select(p => p[1..p.LastIndexOf('_')]).Distinct().ToArray();

    /// <summary>Registra um termo conhecido (ex.: nome do paciente) para ser mascarado.</summary>
    public PiiSession AddTerm(string term, string type = "NOME")
    {
        if (!string.IsNullOrWhiteSpace(term))
            _terms.Add((new Regex(Regex.Escape(term.Trim()), RegexOptions.IgnoreCase), type.ToUpperInvariant()));
        return this;
    }

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        foreach (var (regex, type) in _terms)
            text = regex.Replace(text, m => PlaceholderFor(type, m.Value));

        foreach (var rule in _rules)
            text = rule.Regex.Replace(text, m =>
                rule.Validator is null || rule.Validator(m.Value) ? PlaceholderFor(rule.Type, m.Value) : m.Value);

        return text;
    }

    public string Restore(string? text)
    {
        if (string.IsNullOrEmpty(text) || _placeholderToValue.Count == 0) return text ?? string.Empty;

        var sb = new StringBuilder(text);
        foreach (var (placeholder, value) in _placeholderToValue)
            sb.Replace(placeholder, value);
        return sb.ToString();
    }

    private string PlaceholderFor(string type, string value)
    {
        var key = type + "|" + value;
        if (_valueToPlaceholder.TryGetValue(key, out var existing)) return existing;

        var n = _counters.TryGetValue(type, out var c) ? c + 1 : 1;
        _counters[type] = n;
        var placeholder = $"[{type}_{n}]";
        _valueToPlaceholder[key] = placeholder;
        _placeholderToValue[placeholder] = value;
        return placeholder;
    }
}

/// <summary>
/// Restaura marcadores em streaming. Um marcador pode chegar quebrado entre tokens
/// ("[CP" + "F_1]"), então seguramos o texto a partir de um '[' ainda não fechado.
/// </summary>
public sealed class StreamingRestorer(PiiSession session)
{
    private const int MaxPlaceholderLength = 32;
    private readonly StringBuilder _buffer = new();

    public string Push(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return string.Empty;
        _buffer.Append(chunk);

        var s = _buffer.ToString();
        var cut = s.Length;
        var open = s.LastIndexOf('[');
        if (open >= 0 && s.IndexOf(']', open) < 0 && s.Length - open <= MaxPlaceholderLength)
            cut = open;

        _buffer.Clear().Append(s, cut, s.Length - cut);
        return session.Restore(s[..cut]);
    }

    public string Flush()
    {
        var s = _buffer.ToString();
        _buffer.Clear();
        return session.Restore(s);
    }
}
