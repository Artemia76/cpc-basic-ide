// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System.Globalization;
using System.Text;
using CpcBasic.Core;
using CpcBasic.Core.Codegen;

namespace CpcBasic.Remote;

/// <summary>
/// Les commandes de mise au point tapées au clavier (D278) : CpcBasic.Cli --emu. Une seule commande, ou une suite de
/// commandes lues une par une (les points d'arrêt n'existent que pendant la connexion, donc dans ce second mode).
/// </summary>
public sealed class RemoteConsole(GdbClient client, TextWriter output, CompilerOptions? options = null)
{
    /// <summary>Cases de tableau montrées par vars.</summary>
    const int CellsShown = 8;

    const int BytesPerLine = 16;

    readonly CompilerOptions options = options ?? CompilerOptions.Default;
    readonly List<(BreakKind Kind, int Address, int Length)> breaks = [];

    public const string Help = """
        Adresses et nombres : 16384, &4000, #4000 ou 0x4000 (dans une fenêtre CMD, « & » sépare deux commandes : préférez #).
          regs                        montre les registres
          set HL=#1234                change un registre (AF, BC, DE, HL, SP, PC, IX, IY, AF', BC', DE', HL', IR, A, F, B...)
          read #C000 64               montre la mémoire telle que le Z80 la voit (ROM comprises) ;
                                      #1C000 et au-delà de #10000 : toujours la mémoire vive
          write #4000 3E 01           écrit des octets (en hexadécimal)
          inject jeu.bas              compile le programme et le place dans la mémoire du CPC
          vars jeu.bas                montre les variables du programme
          get jeu.bas SCORE%          montre une variable, ou une case : get jeu.bas T(3)
          let jeu.bas SCORE%=500      change un nombre
          step [10]                   exécute une ou plusieurs instructions
          state                       ROM, banques, mode de l'écran
          reset                       redémarre le CPC
        Seulement dans la suite de commandes (--emu sans commande) :
          break #4000                 arrête le CPC quand il arrive à cette adresse
          watch #4A48 [2] [r|w|a]     arrête quand cette zone est écrite (w, par défaut), lue (r) ou les deux (a)
          breaks                      liste des arrêts ; delete #4000 en enlève un, delete all tous
          continue, pause             fait repartir ou arrête le CPC
          help, quit                  cette aide ; fin (le CPC repart)
        """;

    sealed class UsageException(string message) : Exception(message);

    /// <summary>Exécute une commande. Rend faux si elle a échoué ; l'erreur est écrite.</summary>
    /// <param name="interactive">Faux : commande seule, la connexion se ferme juste après.</param>
    public async Task<bool> ExecuteAsync(IReadOnlyList<string> words, bool interactive)
    {
        if (words.Count == 0)
            return true;
        try
        {
            string command = words[0].ToLowerInvariant();
            if (!interactive && command is "break" or "watch" or "breaks" or "delete" or "continue" or "pause")
                throw new UsageException($"{command} ne sert que dans une suite de commandes (--emu sans commande) : " +
                                         "le CPC repart et les arrêts sont effacés à la fin de la connexion.");
            await RunAsync(command, words.Skip(1).ToList());
            return true;
        }
        catch (Exception ex) when (ex is UsageException or ArgumentException or GdbException or IOException or UnauthorizedAccessException)
        {
            output.WriteLine(ex.Message);
            return false;
        }
    }

    /// <summary>Lit et exécute des commandes jusqu'à « quit », la fin du texte ou la perte de la connexion.</summary>
    public async Task RunInteractiveAsync(TextReader input)
    {
        output.WriteLine("Connecté : le CPC est en pause. « continue » le fait repartir, « help » montre les commandes, « quit » termine.");
        Task<string?>? line = null;
        while (client.IsConnected)
        {
            if (line is null)
            {
                output.Write("> ");
                output.Flush();
                line = Task.Run(input.ReadLine);
            }
            if (client.IsRunning && !line.IsCompleted)
            {
                // Le CPC tourne : on attend une commande ou un point d'arrêt, le premier des deux
                using var abandon = new CancellationTokenSource();
                Task<StopEvent> stop = client.WaitForStopAsync(abandon.Token);
                await Task.WhenAny(line, stop);
                abandon.Cancel();
                try
                {
                    StopEvent reached = await stop;
                    output.WriteLine();
                    await ShowStopAsync(reached);
                    output.Write("> ");
                    output.Flush();
                }
                catch (OperationCanceledException) { }
                catch (GdbException ex)
                {
                    output.WriteLine();
                    output.WriteLine(ex.Message);
                    return;
                }
            }

            string? text = await line;
            line = null;
            List<string> words = Split(text ?? "quit");
            if (words.Count > 0 && words[0].ToLowerInvariant() is "quit" or "exit")
                return;
            await ExecuteAsync(words, interactive: true);
        }
    }

    /// <summary>Découpe une ligne en mots ; un nom de fichier avec des espaces s'écrit entre guillemets.</summary>
    public static List<string> Split(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool quoted = false, started = false;
        foreach (char c in line)
        {
            if (c == '"')
                (quoted, started) = (!quoted, true);
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (started)
                    words.Add(word.ToString());
                word.Clear();
                started = false;
            }
            else
            {
                word.Append(c);
                started = true;
            }
        }
        if (started)
            words.Add(word.ToString());
        return words;
    }

    async Task RunAsync(string command, List<string> arguments)
    {
        switch (command)
        {
            case "help":
                output.WriteLine(Help);
                break;

            case "regs":
                Show(await PausedAsync(() => client.ReadRegistersAsync()));
                break;

            case "set":
            {
                (string name, string value) = Assignment(arguments, "set HL=#1234");
                int number = Integer(value);
                Show(await PausedAsync(async () =>
                {
                    CpcRegisters registers = await client.ReadRegistersAsync();
                    registers[name] = number;
                    await client.WriteRegistersAsync(registers);
                    return registers;
                }));
                break;
            }

            case "read":
            {
                Need(arguments, 1, 2, "read #C000 64");
                int address = Integer(arguments[0]);
                int length = arguments.Count > 1 ? Integer(arguments[1]) : 64;
                if (address < 0 || length is < 1 or > 0x100000)
                    throw new UsageException("Une adresse et une longueur positives sont attendues (1 Mo au plus).");
                byte[] bytes = await PausedAsync(() => client.ReadMemoryAsync(address, length));
                for (int at = 0; at < length; at += BytesPerLine)
                {
                    byte[] row = bytes.Skip(at).Take(BytesPerLine).ToArray();
                    string hex = string.Join(' ', row.Select(b => b.ToString("X2")));
                    string text = string.Concat(row.Select(b => CharacterSet.Glyph(b, options.Language) ?? '·'));
                    output.WriteLine($"&{address + at:X4}  {hex.PadRight(3 * BytesPerLine)} {text}");
                }
                break;
            }

            case "write":
            {
                Need(arguments, 2, int.MaxValue, "write #4000 3E 01");
                int address = Integer(arguments[0]);
                byte[] bytes = arguments.Skip(1).Select(HexByte).ToArray();
                if (address < 0)
                    throw new UsageException("Une adresse positive est attendue.");
                await PausedAsync(async () => { await client.WriteMemoryAsync(address, bytes); return 0; });
                output.WriteLine($"{bytes.Length} octet(s) écrit(s) en &{address:X4}.");
                break;
            }

            case "inject":
                Need(arguments, 1, 1, "inject jeu.bas");
                await InjectAsync(Compile(arguments[0]));
                break;

            case "vars":
            {
                Need(arguments, 1, 1, "vars jeu.bas");
                BasicVariables variables = VariablesOf(arguments[0]);
                await PausedAsync(async () =>
                {
                    await WarnIfAbsentAsync(variables);
                    foreach (ProgramSymbol symbol in variables.Symbols.OrderBy(s => s.Shown, StringComparer.Ordinal))
                        output.WriteLine($"&{symbol.Address:X4}  {symbol.Shown} {await DescribeAsync(variables, symbol)}");
                    return 0;
                });
                if (variables.Symbols.Count == 0)
                    output.WriteLine("Ce programme n'a pas de variable.");
                break;
            }

            case "get":
            {
                Need(arguments, 2, int.MaxValue, "get jeu.bas SCORE%");
                BasicVariables variables = VariablesOf(arguments[0]);
                (ProgramSymbol symbol, int[] indexes, string shown) = Target(variables, string.Concat(arguments.Skip(1)));
                await PausedAsync(async () =>
                {
                    await WarnIfAbsentAsync(variables);
                    int address = await variables.AddressOfAsync(symbol, indexes);
                    output.WriteLine($"&{address:X4}  {shown} = {Text(await variables.ReadAsync(symbol, indexes))}");
                    return 0;
                });
                break;
            }

            case "let":
            {
                Need(arguments, 2, int.MaxValue, "let jeu.bas SCORE%=500");
                (string name, string value) = Assignment(arguments.Skip(1).ToList(), "let jeu.bas SCORE%=500");
                BasicVariables variables = VariablesOf(arguments[0]);
                (ProgramSymbol symbol, int[] indexes, string shown) = Target(variables, name);
                double number = Number(value);
                await PausedAsync(async () =>
                {
                    // Écrire aux adresses d'un autre programme abîmerait la mémoire : ici on refuse
                    if (!await variables.IsLoadedAsync())
                        throw new UsageException(NotLoaded + " Rien n'a été changé.");
                    await variables.WriteAsync(symbol, indexes, number);
                    int address = await variables.AddressOfAsync(symbol, indexes);
                    output.WriteLine($"&{address:X4}  {shown} = {Text(await variables.ReadAsync(symbol, indexes))}");
                    return 0;
                });
                break;
            }

            case "step":
            {
                Need(arguments, 0, 1, "step 10");
                int count = arguments.Count > 0 ? Integer(arguments[0]) : 1;
                if (count is < 1 or > 100000)
                    throw new UsageException("step attend un nombre d'instructions de 1 à 100000.");
                if (client.IsRunning)
                    await client.PauseAsync();
                StopEvent stop = new(StopReason.Stopped);
                for (int i = 0; i < count && stop.Reason == StopReason.Stopped; i++)
                    stop = await client.StepAsync();
                await ShowStopAsync(stop);
                break;
            }

            case "state":
                output.WriteLine((await PausedAsync(() => client.MonitorAsync("state"))).TrimEnd());
                break;

            case "reset":
                await PausedAsync(() => client.MonitorAsync("reset"));
                output.WriteLine("CPC redémarré.");
                break;

            case "break":
                Need(arguments, 1, 1, "break #4000");
                await AddAsync(BreakKind.Execute, Integer(arguments[0]), 1);
                break;

            case "watch":
            {
                Need(arguments, 1, 3, "watch #4A48 2 w");
                BreakKind kind = BreakKind.Write;
                int length = 1;
                foreach (string word in arguments.Skip(1))
                    switch (word.ToLowerInvariant())
                    {
                        case "r": kind = BreakKind.Read; break;
                        case "w": kind = BreakKind.Write; break;
                        case "a": kind = BreakKind.Access; break;
                        default: length = Integer(word); break;
                    }
                await AddAsync(kind, Integer(arguments[0]), length);
                break;
            }

            case "breaks":
                if (breaks.Count == 0)
                    output.WriteLine("Aucun arrêt.");
                foreach ((BreakKind kind, int address, int length) in breaks)
                    output.WriteLine($"&{address:X4}  {KindName(kind)}{(length > 1 ? $", {length} octets" : "")}");
                break;

            case "delete":
            {
                Need(arguments, 1, 1, "delete #4000, ou delete all");
                bool all = arguments[0].Equals("all", StringComparison.OrdinalIgnoreCase);
                int address = all ? 0 : Integer(arguments[0]);
                var removed = breaks.Where(b => all || b.Address == address).ToList();
                if (removed.Count == 0 && !all)
                    throw new UsageException($"Aucun arrêt en &{address:X4}.");
                await PausedAsync(async () =>
                {
                    foreach (var item in removed)
                    {
                        await client.RemoveBreakAsync(item.Kind, item.Address, item.Length);
                        breaks.Remove(item);
                    }
                    return 0;
                });
                output.WriteLine($"{removed.Count} arrêt(s) enlevé(s).");
                break;
            }

            case "continue":
                if (!client.IsRunning)
                    await client.ContinueAsync();
                output.WriteLine("Le CPC tourne.");
                break;

            case "pause":
                await ShowStopAsync(await client.PauseAsync());
                break;

            default:
                throw new UsageException($"Commande inconnue : {command}. « help » montre les commandes.");
        }
    }

    // ---------- Programme compilé ----------

    const string NotLoaded = "Ce programme n'est pas dans la mémoire du CPC, ou il a été compilé avec d'autres réglages.";

    CompileResult Compile(string path)
    {
        if (!File.Exists(path))
            throw new UsageException($"Fichier introuvable : {path}");
        CompileResult result = Compiler.CompileToDisk(File.ReadAllText(path), "PROG", options);
        if (!result.Success)
            throw new UsageException(string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.Message)));
        return result;
    }

    BasicVariables VariablesOf(string path) => new(client, Compile(path), options.Language);

    async Task InjectAsync(CompileResult compiled)
    {
        byte[] code = compiled.Program!.Code;
        await PausedAsync(async () => { await client.WriteRamAsync(compiled.Start, code); return 0; });
        output.WriteLine($"{code.Length} octets placés de &{compiled.Start:X4} à &{compiled.Start + code.Length - 1:X4}.");
        output.WriteLine($"Sur le CPC, à l'invite Ready, tapez CALL &{compiled.Start:X4}");
        if (compiled.Missing.Count > 0)
            output.WriteLine($"Ce programme lance aussi {string.Join(", ", compiled.Missing)} : à mettre sur une disquette dans l'émulateur.");
    }

    async Task WarnIfAbsentAsync(BasicVariables variables)
    {
        if (!await variables.IsLoadedAsync())
            output.WriteLine($"ATTENTION : {NotLoaded} Les valeurs ci-dessous sont sans doute fausses.");
    }

    static async Task<string> DescribeAsync(BasicVariables variables, ProgramSymbol symbol)
    {
        if (!symbol.IsArray)
            return "= " + Text(await variables.ReadAsync(symbol, []));
        int[]? sizes = await variables.ReadSizesAsync(symbol);
        if (sizes is null)
            return ": tableau pas encore créé";
        IReadOnlyList<object> cells = await variables.ReadCellsAsync(symbol, CellsShown) ?? [];
        string more = sizes.Aggregate(1L, (total, size) => total * size) > cells.Count ? ", ..." : "";
        return $": DIM ({string.Join(", ", sizes.Select(s => s - 1))}) = {string.Join(", ", cells.Select(Text))}{more}";
    }

    // SCORE%, T(3) ou T(2, 5)
    static (ProgramSymbol Symbol, int[] Indexes, string Shown) Target(BasicVariables variables, string text)
    {
        int open = text.IndexOf('(');
        if (open < 0)
        {
            ProgramSymbol simple = variables.Find(text, array: false);
            return (simple, [], simple.Shown);
        }
        if (!text.EndsWith(')'))
            throw new UsageException("Une case de tableau s'écrit T(3) ou T(2, 5).");
        ProgramSymbol array = variables.Find(text[..open], array: true);
        int[] indexes = text[(open + 1)..^1].Split(',').Select(Integer).ToArray();
        return (array, indexes, $"{array.Shown[..^2]}({string.Join(", ", indexes)})");
    }

    // ---------- Arrêts ----------

    async Task AddAsync(BreakKind kind, int address, int length)
    {
        if (address is < 0 or > 0xFFFF || length < 1 || address + length > 0x10000)
            throw new UsageException("Un arrêt se place de &0000 à &FFFF.");
        if (breaks.Contains((kind, address, length)))
            throw new UsageException($"Cet arrêt existe déjà en &{address:X4}.");
        await PausedAsync(async () => { await client.AddBreakAsync(kind, address, length); return 0; });
        breaks.Add((kind, address, length));
        output.WriteLine($"Arrêt en &{address:X4} : {KindName(kind)}.");
    }

    static string KindName(BreakKind kind) => kind switch
    {
        BreakKind.Execute => "exécution",
        BreakKind.Write => "écriture",
        BreakKind.Read => "lecture",
        _ => "lecture ou écriture"
    };

    async Task ShowStopAsync(StopEvent stop)
    {
        string place = stop.Address is int a ? $" en &{a:X4}" : "";
        output.WriteLine(stop.Reason switch
        {
            StopReason.Breakpoint => "Point d'arrêt atteint.",
            StopReason.Write => $"Arrêt : mémoire écrite{place}.",
            StopReason.Read => $"Arrêt : mémoire lue{place}.",
            StopReason.Access => $"Arrêt : mémoire lue ou écrite{place}.",
            _ => "CPC arrêté."
        });
        Show(await client.ReadRegistersAsync());
    }

    // Fait la pause et la reprise ; un point d'arrêt atteint juste à ce moment est annoncé, et le CPC reste arrêté
    async Task<T> PausedAsync<T>(Func<Task<T>> work)
    {
        StopEvent? reached = null;
        T result = await client.WithPausedAsync(work, stop => reached = stop);
        if (reached is not null)
            await ShowStopAsync(reached);
        return result;
    }

    void Show(CpcRegisters registers)
    {
        output.WriteLine(string.Join("  ", CpcRegisters.Names.Take(8).Select(n => $"{n}={registers[n]:X4}")));
        output.WriteLine(string.Join("  ", CpcRegisters.Names.Skip(8).Select(n => $"{n}={registers[n]:X4}"))
                         + $"  indicateurs={Flags(registers["F"])}");
    }

    static string Flags(int f) => string.Concat("SZ5H3PNC".Select((name, i) => (f & (0x80 >> i)) != 0 ? name : '-'));

    // ---------- Lecture des mots ----------

    static string Text(object value) => value switch
    {
        string text => $"\"{text}\"",
        double real => real.ToString("G10", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };

    static void Need(List<string> arguments, int least, int most, string example)
    {
        if (arguments.Count < least || arguments.Count > most)
            throw new UsageException($"Exemple : {example}");
    }

    static (string Name, string Value) Assignment(List<string> arguments, string example)
    {
        string[] sides = string.Concat(arguments).Split('=', 2);
        if (sides.Length != 2 || sides[0].Trim().Length == 0 || sides[1].Trim().Length == 0)
            throw new UsageException($"Exemple : {example}");
        return (sides[0].Trim(), sides[1].Trim());
    }

    static double Number(string text)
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
        throw new UsageException($"Ce n'est pas un nombre : {text}");
    }

    static int Integer(string text)
    {
        double value = Number(text);
        return value == Math.Floor(value) && Math.Abs(value) <= int.MaxValue
            ? (int)value : throw new UsageException($"Un nombre entier est attendu : {text}");
    }

    static byte HexByte(string text) =>
        byte.TryParse(text.TrimStart('&', '#'), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte value)
            ? value : throw new UsageException($"Ce n'est pas un octet en hexadécimal : {text}");
}
