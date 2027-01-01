// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

namespace CpcBasic.Remote;

/// <summary>
/// Les registres du Z80 (D278). Un registre double se lit et s'écrit par son nom : AF, BC, DE, HL, SP, PC, IX, IY, AF', BC',
/// DE', HL', IR ; un registre simple aussi : A, F, B, C, D, E, H, L, I, R.
/// </summary>
public sealed class CpcRegisters
{
    /// <summary>Ordre du Z80 dans GDB. PC y tient sur 4 octets, les autres sur 2, poids faible en premier.</summary>
    public static readonly IReadOnlyList<string> Names =
        ["AF", "BC", "DE", "HL", "SP", "PC", "IX", "IY", "AF'", "BC'", "DE'", "HL'", "IR"];

    const int ProgramCounter = 5;

    /// <summary>Taille de tous les registres dans un message.</summary>
    public const int Size = 28;

    readonly ushort[] values = new ushort[13];

    public ushort AF { get => values[0]; set => values[0] = value; }
    public ushort BC { get => values[1]; set => values[1] = value; }
    public ushort DE { get => values[2]; set => values[2] = value; }
    public ushort HL { get => values[3]; set => values[3] = value; }
    public ushort SP { get => values[4]; set => values[4] = value; }
    public ushort PC { get => values[ProgramCounter]; set => values[ProgramCounter] = value; }
    public ushort IX { get => values[6]; set => values[6] = value; }
    public ushort IY { get => values[7]; set => values[7] = value; }
    public ushort IR { get => values[12]; set => values[12] = value; }

    /// <summary>Lit ou écrit un registre par son nom. Nom inconnu ou valeur trop grande : ArgumentException.</summary>
    public int this[string name]
    {
        get
        {
            (int index, int shift, int mask) = Find(name);
            return (values[index] >> shift) & mask;
        }
        set
        {
            (int index, int shift, int mask) = Find(name);
            if (value < 0 || value > mask)
                throw new ArgumentException($"{name.ToUpperInvariant()} va de 0 à &{mask:X}.");
            values[index] = (ushort)((values[index] & ~(mask << shift)) | (value << shift));
        }
    }

    static (int Index, int Shift, int Mask) Find(string name)
    {
        string wanted = name.Trim().ToUpperInvariant();
        for (int i = 0; i < Names.Count; i++)
        {
            string pair = Names[i];
            if (wanted == pair)
                return (i, 0, 0xFFFF);
            // A, F, B... et I, R : moitié haute ou basse d'un registre double (pas pour SP, PC, IX, IY ni la deuxième série)
            if (wanted.Length == 1 && pair.Length == 2 && pair is not ("SP" or "PC" or "IX" or "IY"))
            {
                if (wanted[0] == pair[0])
                    return (i, 8, 0xFF);
                if (wanted[0] == pair[1])
                    return (i, 0, 0xFF);
            }
        }
        throw new ArgumentException($"Registre inconnu : {name}. Registres : {string.Join(", ", Names)}, A, F, B, C, D, E, H, L, I, R.");
    }

    internal static CpcRegisters Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
            throw new GdbException($"Registres : {Size} octets attendus, {bytes.Length} reçus.");
        var registers = new CpcRegisters();
        int at = 0;
        for (int i = 0; i < Names.Count; i++)
        {
            registers.values[i] = (ushort)(bytes[at] | bytes[at + 1] << 8);
            at += i == ProgramCounter ? 4 : 2;
        }
        return registers;
    }

    internal byte[] Encode()
    {
        var bytes = new byte[Size];
        int at = 0;
        for (int i = 0; i < Names.Count; i++)
        {
            bytes[at] = (byte)values[i];
            bytes[at + 1] = (byte)(values[i] >> 8);
            at += i == ProgramCounter ? 4 : 2;
        }
        return bytes;
    }
}
