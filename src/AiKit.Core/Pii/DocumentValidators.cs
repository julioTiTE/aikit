namespace AiKit.Core.Pii;

/// <summary>Validação de dígitos verificadores, para reduzir falso positivo do mascaramento.</summary>
public static class DocumentValidators
{
    public static bool IsValidCpf(string value)
    {
        var d = Digits(value);
        if (d.Length != 11 || d.All(x => x == d[0])) return false;

        var sum = 0;
        for (var i = 0; i < 9; i++) sum += d[i] * (10 - i);
        var r = sum % 11;
        var dv1 = r < 2 ? 0 : 11 - r;
        if (d[9] != dv1) return false;

        sum = 0;
        for (var i = 0; i < 10; i++) sum += d[i] * (11 - i);
        r = sum % 11;
        var dv2 = r < 2 ? 0 : 11 - r;
        return d[10] == dv2;
    }

    /// <summary>Cartão Nacional de Saúde: soma ponderada (pesos 15..1) divisível por 11.</summary>
    public static bool IsValidCns(string value)
    {
        var d = Digits(value);
        if (d.Length != 15 || d[0] is not (1 or 2 or 7 or 8 or 9)) return false;

        var sum = 0;
        for (var i = 0; i < 15; i++) sum += d[i] * (15 - i);
        return sum % 11 == 0;
    }

    private static int[] Digits(string value) =>
        value.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
}
