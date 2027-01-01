// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System.Globalization;
using CpcBasic.Core;
using CpcBasic.Core.Codegen;
using CpcBasic.Core.Language;

namespace CpcBasic.Remote;

/// <summary>
/// Les variables d'un programme compilé, lues et changées par leur nom dans la mémoire du CPC (D278).
/// Le CPC doit être arrêté (GdbClient.WithPausedAsync). Tout passe par la mémoire vive à plat : un programme chargé
/// sous &amp;4000 est ainsi lu même si la ROM basse est branchée.
/// </summary>
public sealed class BasicVariables
{
    readonly GdbClient client;
    readonly GeneratedProgram program;
    readonly int start;
    readonly CpcLanguage language;

    /// <param name="language">Table des caractères pour montrer les textes.</param>
    public BasicVariables(GdbClient client, CompileResult compiled, CpcLanguage language = CpcLanguage.French)
    {
        this.client = client;
        program = compiled.Program ?? throw new ArgumentException("Le programme n'a pas été compilé.", nameof(compiled));
        start = compiled.Start;
        this.language = language;
    }

    public IReadOnlyList<ProgramSymbol> Symbols => program.Symbols;

    /// <summary>
    /// Vrai si ce programme, compilé avec les mêmes réglages, est bien dans la mémoire. Seules les instructions sont
    /// comparées : la suite contient les variables. Faux : les adresses ne veulent rien dire.
    /// </summary>
    public async Task<bool> IsLoadedAsync(CancellationToken cancel = default)
    {
        byte[] memory = await client.ReadRamAsync(start, program.InstructionSize, cancel);
        return memory.AsSpan().SequenceEqual(program.Code.AsSpan(0, program.InstructionSize));
    }

    /// <summary>
    /// Trouve une variable ou un tableau par son nom. Le signe est facultatif s'il n'y a pas d'ambiguïté : SCORE et SCORE%
    /// trouvent la même variable, SCORE trouve aussi SCORE! ou LONG SCORE.
    /// </summary>
    public ProgramSymbol Find(string name, bool array)
    {
        string wanted = name.Trim().ToUpperInvariant();
        List<ProgramSymbol> sameKind = Symbols.Where(s => s.IsArray == array).ToList();
        if (sameKind.FirstOrDefault(s => s.Name == wanted) is ProgramSymbol exact)
            return exact;

        string bare = wanted.TrimEnd('%');
        List<ProgramSymbol> close = wanted.EndsWith('%')
            ? sameKind.Where(s => s.Name == bare).ToList()
            : sameKind.Where(s => s.Name.TrimEnd('%', '!', '$', '&') == bare).ToList();
        if (close.Count == 1)
            return close[0];
        string shown = array ? wanted + "()" : wanted;
        throw new ArgumentException(close.Count == 0
            ? $"{shown} n'existe pas dans ce programme."
            : $"{shown} : plusieurs variables possibles ({string.Join(", ", close.Select(s => s.Shown))}). Écrivez le signe.");
    }

    /// <summary>Nombre de cases de chaque dimension, ou null si DIM n'a pas encore été exécuté.</summary>
    public async Task<int[]?> ReadSizesAsync(ProgramSymbol array, CancellationToken cancel = default) =>
        (await ReadHeaderAsync(array, cancel)).Sizes;

    /// <summary>
    /// Valeur d'une variable ou d'une case : int (octet, entier, entier long), double ou string.
    /// indexes : les numéros de la case, aucun pour une variable simple.
    /// </summary>
    public async Task<object> ReadAsync(ProgramSymbol symbol, IReadOnlyList<int> indexes, CancellationToken cancel = default)
    {
        int address = await AddressOfAsync(symbol, indexes, cancel);
        return await DecodeAsync(symbol.Type, await client.ReadRamAsync(address, SizeOf(symbol.Type), cancel), cancel);
    }

    /// <summary>Les premières cases d'un tableau, dans l'ordre de la mémoire ; null si DIM n'a pas encore été exécuté.</summary>
    public async Task<IReadOnlyList<object>?> ReadCellsAsync(ProgramSymbol array, int most, CancellationToken cancel = default)
    {
        (int cells, int[]? sizes) = await ReadHeaderAsync(array, cancel);
        if (sizes is null)
            return null;
        int count = (int)Math.Min(most, sizes.Aggregate(1L, (total, size) => total * size));
        int cell = SizeOf(array.Type);
        byte[] bytes = await client.ReadRamAsync(cells, count * cell, cancel);
        var values = new List<object>();
        for (int i = 0; i < count; i++)
            values.Add(await DecodeAsync(array.Type, bytes.AsMemory(i * cell, cell), cancel));
        return values;
    }

    /// <summary>
    /// Change un nombre. Les textes ne se changent pas : leurs lettres sont ailleurs, dans une zone gérée par le programme.
    /// </summary>
    public async Task WriteAsync(ProgramSymbol symbol, IReadOnlyList<int> indexes, double value, CancellationToken cancel = default)
    {
        byte[] bytes = Encode(symbol, value);   // d'abord : une valeur refusée ne touche pas à la mémoire
        await client.WriteRamAsync(await AddressOfAsync(symbol, indexes, cancel), bytes, cancel);
    }

    /// <summary>Adresse de la valeur, de 0 à &amp;FFFF.</summary>
    public async Task<int> AddressOfAsync(ProgramSymbol symbol, IReadOnlyList<int> indexes, CancellationToken cancel = default)
    {
        if (indexes.Count != symbol.Dimensions)
            throw new ArgumentException(symbol.IsArray
                ? $"{symbol.Shown} a {symbol.Dimensions} dimension(s) : il faut autant de numéros de case."
                : $"{symbol.Shown} n'est pas un tableau.");
        if (!symbol.IsArray)
            return symbol.Address;

        (int cells, int[]? sizes) = await ReadHeaderAsync(symbol, cancel);
        if (sizes is null)
            throw new ArgumentException($"{symbol.Shown} n'existe pas encore : le programme n'a pas exécuté son DIM.");
        int position = 0;
        for (int i = 0; i < sizes.Length; i++)   // la dernière dimension change le plus vite (D061)
        {
            if (indexes[i] < 0 || indexes[i] >= sizes[i])
                throw new ArgumentException($"{symbol.Shown} : le numéro de case {indexes[i]} doit aller de 0 à {sizes[i] - 1}.");
            position = position * sizes[i] + indexes[i];
        }
        return cells + position * SizeOf(symbol.Type);
    }

    /// <summary>Taille d'une valeur dans la mémoire (pour un texte : sa fiche).</summary>
    public static int SizeOf(VarType type) => type switch
    {
        VarType.Byte => 1,
        VarType.String => 3,
        VarType.Long => 4,
        VarType.Real => 5,
        _ => 2
    };

    async Task<(int Cells, int[]? Sizes)> ReadHeaderAsync(ProgramSymbol array, CancellationToken cancel)
    {
        if (!array.IsArray)
            throw new ArgumentException($"{array.Shown} n'est pas un tableau.");
        byte[] header = await client.ReadRamAsync(array.Address, 2 + 2 * array.Dimensions, cancel);
        int Word(int at) => header[at] | header[at + 1] << 8;
        int cells = Word(0);
        return cells == 0 ? (0, null) : (cells, Enumerable.Range(1, array.Dimensions).Select(i => Word(2 * i)).ToArray());
    }

    async Task<object> DecodeAsync(VarType type, ReadOnlyMemory<byte> value, CancellationToken cancel)
    {
        byte[] bytes = value.ToArray();
        switch (type)
        {
            case VarType.Byte:
                return (int)bytes[0];
            case VarType.Real:
                return LocoReal.Decode(bytes);
            case VarType.Long:
                return bytes[0] | bytes[1] << 8 | bytes[2] << 16 | bytes[3] << 24;
            case VarType.String:
                byte[] letters = bytes[0] == 0 ? [] : await client.ReadRamAsync(bytes[1] | bytes[2] << 8, bytes[0], cancel);
                return string.Concat(letters.Select(code => CharacterSet.Glyph(code, language) ?? '·'));
            default:
                return (int)(short)(bytes[0] | bytes[1] << 8);
        }
    }

    static byte[] Encode(ProgramSymbol symbol, double value)
    {
        if (symbol.Type == VarType.String)
            throw new ArgumentException($"{symbol.Shown} est un texte : seuls les nombres peuvent être changés.");
        if (symbol.Type == VarType.Real)
            return LocoReal.Encode(value) ?? throw new ArgumentException($"{symbol.Shown} : nombre trop grand.");

        // Entier : jusqu'à 65535, pour accepter aussi une adresse (&C000)
        (double low, double high) = symbol.Type switch
        {
            VarType.Byte => (0, 255),
            VarType.Long => (int.MinValue, int.MaxValue),
            _ => (-32768.0, 65535.0)
        };
        if (value != Math.Floor(value) || value < low || value > high)
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"{symbol.Shown} : il faut un nombre entier de {low} à {high}."));
        long whole = (long)value;
        return Enumerable.Range(0, SizeOf(symbol.Type)).Select(i => (byte)(whole >> (8 * i))).ToArray();
    }
}
