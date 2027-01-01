// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System.Globalization;

namespace CpcBasic.Remote;

/// <summary>Nombres et valeurs tels qu'on les tape et qu'on les montre (D278, D279).</summary>
static class BasicText
{
    /// <summary>1234, -5, 2.5, &amp;4000, #4000 ou 0x4000. Autre chose : ArgumentException.</summary>
    public static double Number(string text)
    {
        string word = text.Trim();
        string? hex = word.StartsWith('&') || word.StartsWith('#') ? word[1..]
            : word.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? word[2..] : null;
        if (hex is not null)
        {
            if (int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value))
                return value;
        }
        else if (double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out double real))
            return real;
        throw new ArgumentException($"Ce n'est pas un nombre : {text}");
    }

    public static int Integer(string text)
    {
        double value = Number(text);
        return value == Math.Floor(value) && Math.Abs(value) <= int.MaxValue
            ? (int)value : throw new ArgumentException($"Un nombre entier est attendu : {text}");
    }

    /// <summary>Sépare « SCORE% = 500 ».</summary>
    public static (string Name, string Value) Assignment(string text, string example)
    {
        string[] sides = text.Split('=', 2);
        if (sides.Length != 2 || sides[0].Trim().Length == 0 || sides[1].Trim().Length == 0)
            throw new ArgumentException($"Exemple : {example}");
        return (sides[0].Trim(), sides[1].Trim());
    }

    /// <summary>Une valeur de BasicVariables, comme dans un programme BASIC.</summary>
    public static string Show(object value) => value switch
    {
        string text => $"\"{text}\"",
        double real => real.ToString("G10", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };
}
