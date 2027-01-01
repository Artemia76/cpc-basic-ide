// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using CpcBasic.Core;
using CpcBasic.Core.Codegen;

namespace CpcBasic.Remote;

/// <summary>Où en est le programme suivi.</summary>
public enum LiveState
{
    /// <summary>Le programme de l'éditeur n'est pas compilé.</summary>
    NoProgram,
    /// <summary>Aucun émulateur ne répond ; l'appel suivant réessaie.</summary>
    NoEmulator,
    /// <summary>Le CPC ne contient pas ce programme.</summary>
    NotLoaded,
    Running,
    Paused,
    /// <summary>Débogage : le programme est terminé, le CPC est arrêté juste avant d'attendre une touche.</summary>
    Ended
}

/// <param name="Values">Une par variable ou tableau, dans l'ordre de BasicVariables.Symbols ; vide si les valeurs
/// n'ont pas de sens (états NoProgram, NoEmulator, NotLoaded).</param>
/// <param name="Debugging">Les points d'arrêt sont en place.</param>
/// <param name="Line">État Paused : ligne de l'éditeur en cours ou sur le point d'être exécutée ; null si elle est inconnue.</param>
/// <param name="Error">Ce qu'a répondu l'émulateur (état NoEmulator).</param>
public sealed record LiveSnapshot(LiveState State, IReadOnlyList<LiveValue> Values, bool Debugging = false, int? Line = null,
                                  string? Error = null);

/// <param name="Text">« 500 », « "BONJOUR" », « (2, 3) 0, 1, 2, ... » pour un tableau.</param>
public sealed record LiveValue(ProgramSymbol Symbol, string Text);

/// <summary>
/// Un programme suivi pendant qu'il tourne dans un émulateur : ses variables (D279), son lancement, ses points d'arrêt et son
/// pas à pas (D280). C'est le moteur du panneau et du menu Débogage de l'éditeur.
/// RefreshAsync est appelé régulièrement ; il se connecte au besoin, et se reconnecte si l'émulateur a été relancé.
/// Les appels peuvent se croiser (un clic pendant une lecture) : ils passent l'un après l'autre.
/// </summary>
public sealed class LiveProgram(string host = "127.0.0.1", int port = GdbClient.DefaultPort, TimeSpan? timeout = null) : IAsyncDisposable
{
    /// <summary>Cases montrées pour un tableau.</summary>
    const int CellsShown = 12;

    /// <summary>
    /// Attente la plus longue de l'invite Ready : un CPC Plus montre d'abord son menu, où il faut choisir le BASIC.
    /// </summary>
    static readonly TimeSpan PromptLimit = TimeSpan.FromSeconds(60);

    /// <summary>Attente de la ligne suivante pendant un pas ; au-delà (INPUT, longue boucle), le CPC continue.</summary>
    static readonly TimeSpan StepLimit = TimeSpan.FromMilliseconds(400);

    readonly SemaphoreSlim oneAtATime = new(1);
    readonly CancellationTokenSource closing = new();
    CancellationTokenSource? starting;       // RunAsync en cours
    CompileResult? compiled;
    CpcLanguage language;
    GdbClient? client;
    bool disposed;

    // Débogage : points d'arrêt voulus (lignes de l'éditeur) et adresses posées dans l'émulateur
    bool debugging, ended;
    bool stepping;                           // un pas pas encore fini (INPUT, longue boucle) : arrêt à la prochaine ligne
    IReadOnlyList<int> breakLines = [];
    readonly HashSet<int> placed = [];

    /// <summary>Le programme à suivre, ou null s'il n'est pas compilé. Un programme différent met fin au débogage.</summary>
    public void SetProgram(CompileResult? program, CpcLanguage language = CpcLanguage.French)
    {
        CompileResult? next = program?.Program is null ? null : program;
        if (next is null || compiled is null || next.Start != compiled.Start || !next.Program!.Code.AsSpan().SequenceEqual(compiled.Program!.Code))
            debugging = false;               // les points posés sont enlevés au prochain appel
        compiled = next;
        this.language = language;
    }

    /// <summary>Vrai si l'émulateur répond.</summary>
    public async Task<bool> IsEmulatorThereAsync() => await AloneAsync(async () =>
    {
        try
        {
            await ConnectAsync();
            return true;
        }
        catch (GdbException)
        {
            return false;
        }
    });

    /// <summary>Vrai si le CPC s'est arrêté de lui-même : RefreshAsync dira où. Immédiat, ne dérange pas le CPC.</summary>
    public bool HasStopped()
    {
        if (!oneAtATime.Wait(0))
            return false;                    // un autre appel s'en occupe
        try
        {
            return client is { IsConnected: true } && client.HasStopped();
        }
        catch (GdbException)
        {
            return true;                     // connexion perdue : RefreshAsync le dira
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    /// <summary>Lit toutes les variables. Ne lève pas d'erreur si l'émulateur manque : l'état le dit.</summary>
    public Task<LiveSnapshot> RefreshAsync() => AloneAsync(async () =>
    {
        if (disposed || compiled is not CompileResult program)
            return new LiveSnapshot(LiveState.NoProgram, []);
        try
        {
            GdbClient connected = await ConnectAsync();
            var variables = new BasicVariables(connected, program, language);
            bool stoppedAlone = false;
            List<LiveValue>? values = await connected.WithPausedAsync(async () =>
            {
                bool loaded = await variables.IsLoadedAsync();
                if (!loaded && debugging)
                    await EndDebuggingAsync(connected);      // CPC redémarré, ou autre programme lancé par RUN "nom"
                else
                    await PlaceBreaksAsync(connected);       // fin d'un pas, ou programme changé
                return loaded ? await ReadAllAsync(variables) : null;
            }, _ => (stoppedAlone, stepping) = (true, false));
            if (values is null)
            {
                if (stoppedAlone)
                    await connected.ContinueAsync();         // un de nos points d'arrêt, dans un programme qui n'est plus là
                return new LiveSnapshot(LiveState.NotLoaded, []);
            }
            if (connected.IsRunning)
                return new LiveSnapshot(LiveState.Running, values, debugging);

            int? line = await FindLineAsync(connected, program);
            return new LiveSnapshot(ended ? LiveState.Ended : LiveState.Paused, values, debugging, line);
        }
        catch (GdbException ex)
        {
            await DisconnectAsync();
            return new LiveSnapshot(LiveState.NoEmulator, [], Error: ex.Message);
        }
    });

    /// <summary>
    /// Change un nombre : « SCORE%=500 », « T(1, 2)=3 ». Rend la variable et sa nouvelle valeur. Refusé (ArgumentException)
    /// si le CPC ne contient pas ce programme, ou si le nom ou la valeur ne conviennent pas.
    /// </summary>
    public Task<string> AssignAsync(string assignment) => WithVariablesAsync(async variables =>
    {
        if (!await variables.IsLoadedAsync())
            throw new ArgumentException("Ce programme n'est pas dans la mémoire du CPC. Rien n'a été changé.");
        return await variables.AssignAsync(assignment);
    });

    /// <summary>Place le programme dans la mémoire du CPC. Rend l'adresse à appeler.</summary>
    public Task<int> InjectAsync() => WithVariablesAsync(async variables =>
    {
        await variables.InjectAsync();
        return variables.Start;
    });

    // ---------- Lancement ----------

    /// <summary>
    /// Redémarre le CPC, attend l'invite Ready, place le programme et le lance, comme CALL dans le BASIC (les disquettes
    /// restent donc utilisables). Avec debug, les points d'arrêt agissent et la fin du programme arrête le CPC.
    /// </summary>
    public Task RunAsync(bool debug) => AloneAsync(async () =>
    {
        CompileResult program = compiled ?? throw new ArgumentException("Le programme n'est pas compilé.");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        starting = cancel;
        try
        {
            GdbClient connected = await ConnectAsync();
            await connected.PauseAsync();
            await EndDebuggingAsync(connected);
            await connected.MonitorAsync("reset");
            await WaitForPromptAsync(connected, cancel.Token);

            await new BasicVariables(connected, program, language).InjectAsync();
            await JumpToAsync(connected, program.Start);
            if (debug)
                await StartDebuggingAsync(connected);
            await connected.ContinueAsync();
        }
        catch (OperationCanceledException)
        {
            throw new ArgumentException("Lancement abandonné.");
        }
        finally
        {
            starting = null;
            if (client is { IsConnected: true, IsRunning: false })
                await client.ContinueAsync();                // rien n'a été lancé : le CPC ne reste pas figé
        }
        return true;
    });

    /// <summary>Met fin au programme : plus de point d'arrêt, et le CPC redémarre. Abandonne aussi un lancement en cours.</summary>
    public Task StopAsync()
    {
        starting?.Cancel();
        return AloneAsync(async () =>
        {
            GdbClient connected = await ConnectAsync();
            await connected.PauseAsync();
            await EndDebuggingAsync(connected);
            await connected.MonitorAsync("reset");
            await connected.ContinueAsync();
            return true;
        });
    }

    async Task WaitForPromptAsync(GdbClient connected, CancellationToken cancel)
    {
        DateTime limit = DateTime.UtcNow + PromptLimit;
        do
        {
            if (DateTime.UtcNow > limit)
                throw new ArgumentException("Le CPC n'est pas arrivé à l'invite Ready.");
            await connected.ContinueAsync();
            await Task.Delay(100, cancel);
            await connected.PauseAsync();
        }
        while (!await IsAtPromptAsync(connected));
    }

    // Le BASIC attend une ligne : le Z80 est dans la ROM basse (lecture du clavier), appelé par la boucle de l'invite, qui est
    // au même endroit dans le BASIC 1.0 (retour en &C0B3) et le BASIC 1.1 (&C0B2), donc sur tous les CPC
    static async Task<bool> IsAtPromptAsync(GdbClient connected)
    {
        CpcRegisters registers = await connected.ReadRegistersAsync();
        if (registers.PC >= 0x4000 || registers.SP is < 0xBF00 or > 0xBFFE)
            return false;
        // Hors interruption, le système garde &7F (le Gate Array) dans B' ; pendant, BC et BC' sont échangés
        if (registers["BC'"] >> 8 != 0x7F || registers.BC >> 8 == 0x7F)
            return false;
        byte[] stack = await connected.ReadRamAsync(registers.SP, 0xC000 - registers.SP);
        for (int i = 0; i + 1 < stack.Length; i += 2)
            if ((stack[i] | stack[i + 1] << 8) is 0xC0B2 or 0xC0B3)
                return true;
        return false;
    }

    // Ce que fait CALL : curseur éteint, ligne suivante, puis RST 3 (les deux ROM débranchées). Ces quelques octets vont dans
    // la ligne de saisie du BASIC, qui ne sert plus.
    static async Task JumpToAsync(GdbClient connected, int start)
    {
        const int stub = 0xAD00;
        byte[] code =
        [
            0xCD, 0x84, 0xBB,                        // CALL TXT CUR OFF
            0x3E, 0x0D, 0xCD, 0x5A, 0xBB,            // LD A,13 : CALL TXT OUTPUT
            0x3E, 0x0A, 0xCD, 0x5A, 0xBB,            // LD A,10 : CALL TXT OUTPUT
            0xAF,                                    // XOR A : aucun paramètre
            0xDF, (stub + 17) & 0xFF, stub >> 8,     // RST 3 : DW adresse longue
            (byte)start, (byte)(start >> 8), 0xFF
        ];
        await connected.WriteRamAsync(stub, code);
        CpcRegisters registers = await connected.ReadRegistersAsync();
        registers.PC = stub;
        await connected.WriteRegistersAsync(registers);
    }

    // ---------- Points d'arrêt et pas à pas ----------

    /// <summary>
    /// Points d'arrêt, en lignes de l'éditeur. Une ligne sans instruction (REM, DATA) : la suivante qui en a. Ils agissent
    /// tout de suite pendant un débogage, sinon au prochain.
    /// </summary>
    public Task SetBreakLinesAsync(IReadOnlyList<int> lines)
    {
        breakLines = lines;
        return !debugging ? Task.CompletedTask : AloneAsync(async () =>
        {
            if (client is { IsConnected: true } connected)
                await connected.WithPausedAsync(async () => { await PlaceBreaksAsync(connected); return true; });
            return true;
        });
    }

    /// <summary>
    /// Exécute jusqu'au début de la ligne suivante, en entrant dans les GOSUB. Un CPC en pause sans débogage y passe.
    /// </summary>
    public Task StepLineAsync() => AloneAsync(async () =>
    {
        CompileResult program = compiled ?? throw new ArgumentException("Le programme n'est pas compilé.");
        GdbClient connected = await ConnectAsync();
        if (connected.IsRunning && !connected.HasStopped())
            throw new ArgumentException("Le CPC tourne : mettez-le d'abord en pause.");
        if (connected.IsRunning)
            await connected.PauseAsync();
        if (!await new BasicVariables(connected, program, language).IsLoadedAsync())
            throw new ArgumentException("Ce programme n'est pas dans la mémoire du CPC.");
        if (ended)
            throw new ArgumentException("Le programme est terminé.");
        if (!debugging)
            await StartDebuggingAsync(connected);

        // Un point d'arrêt au début de chaque ligne, le temps du pas
        stepping = true;
        await PlaceBreaksAsync(connected);
        await connected.ContinueAsync();
        using var limit = new CancellationTokenSource(StepLimit);
        try
        {
            await connected.WaitForStopAsync(limit.Token);
            stepping = false;
            await PlaceBreaksAsync(connected);
        }
        catch (OperationCanceledException) when (connected.IsConnected) { }   // INPUT, PAUSE... : l'arrêt viendra plus tard
        return true;
    });

    /// <summary>Arrête le CPC, ou le fait repartir. Rend vrai s'il tourne.</summary>
    public Task<bool> TogglePauseAsync() => AloneAsync(async () =>
    {
        GdbClient connected = await ConnectAsync();
        if (connected.IsRunning)
        {
            await connected.PauseAsync();
            stepping = false;
            await PlaceBreaksAsync(connected);
        }
        else
        {
            if (ended)
                await EndDebuggingAsync(connected);          // le CPC attend maintenant une touche, puis redémarre
            await connected.ContinueAsync();
        }
        return connected.IsRunning;
    });

    async Task StartDebuggingAsync(GdbClient connected)
    {
        (debugging, ended, stepping) = (true, false, false);
        await PlaceBreaksAsync(connected);
        await connected.ShowActivityAsync(ClientActivity.Debugging);
    }

    async Task EndDebuggingAsync(GdbClient connected)
    {
        (debugging, ended, stepping) = (false, false, false);
        await PlaceBreaksAsync(connected);
        await connected.ShowActivityAsync(ClientActivity.Watching);
    }

    // Pose et enlève ce qu'il faut pour que l'émulateur ait exactement les points voulus
    async Task PlaceBreaksAsync(GdbClient connected)
    {
        var wanted = new HashSet<int>();
        if (debugging && compiled?.Program is GeneratedProgram program)
        {
            wanted.UnionWith(program.EndAddresses);
            wanted.UnionWith(stepping ? program.Lines.Select(l => l.Address)
                                      : breakLines.Select(line => AddressOf(program, line)).OfType<int>());
        }
        else if (placed.Count > 0)
            await connected.ShowActivityAsync(ClientActivity.Watching);
        foreach (int address in placed.Except(wanted).ToList())
        {
            await connected.RemoveBreakAsync(BreakKind.Execute, address);
            placed.Remove(address);
        }
        foreach (int address in wanted.Except(placed).ToList())
        {
            await connected.AddBreakAsync(BreakKind.Execute, address);
            placed.Add(address);
        }
    }

    /// <summary>Adresse de cette ligne, ou de la suivante qui a des instructions ; null s'il n'y en a plus.</summary>
    static int? AddressOf(GeneratedProgram program, int line) =>
        program.Lines.Where(l => l.Line >= line).MinBy(l => l.Line)?.Address;

    // Ligne où le CPC est arrêté ; note aussi la fin du programme
    async Task<int?> FindLineAsync(GdbClient connected, CompileResult result)
    {
        GeneratedProgram program = result.Program!;
        CpcRegisters registers = await connected.ReadRegistersAsync();
        if (debugging && !ended && program.EndAddresses.Contains(registers.PC))
        {
            ended = true;
            await connected.ShowActivityAsync(ClientActivity.Ended);
        }
        if (ended)
            return null;

        int first = result.Start, end = first + program.InstructionSize;
        if (registers.PC >= first && registers.PC < end)
            return LineAt(registers.PC);

        // Dans une routine ou dans la ROM : la première adresse de retour dans le programme, c'est-à-dire juste après un CALL
        int length = Math.Min(256, 0x10000 - registers.SP);
        byte[] stack = await connected.ReadRamAsync(registers.SP, length);
        for (int i = 0; i + 1 < stack.Length; i += 2)
        {
            int back = stack[i] | stack[i + 1] << 8;
            if (back - 3 >= first && back < end && program.Code[back - 3 - first] is byte call && (call == 0xCD || (call & 0xC7) == 0xC4))
                return LineAt(back - 1);
        }
        return null;

        int? LineAt(int address) => program.Lines.LastOrDefault(l => l.Address <= address)?.Line;
    }

    // ---------- Connexion ----------

    /// <summary>Se déconnecte : points d'arrêt effacés, et le CPC repart s'il était en pause.</summary>
    public async ValueTask DisposeAsync()
    {
        closing.Cancel();
        await AloneAsync(async () =>
        {
            disposed = true;
            await DisconnectAsync();
            return true;
        });
    }

    async Task<T> AloneAsync<T>(Func<Task<T>> work)
    {
        await oneAtATime.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    Task<T> WithVariablesAsync<T>(Func<BasicVariables, Task<T>> work) => AloneAsync(async () =>
    {
        if (compiled is not CompileResult program)
            throw new ArgumentException("Le programme n'est pas compilé.");
        GdbClient connected = await ConnectAsync();
        return await connected.WithPausedAsync(() => work(new BasicVariables(connected, program, language)));
    });

    // La connexion met le CPC en pause : on le fait repartir aussitôt
    async Task<GdbClient> ConnectAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (client is { IsConnected: true })
            return client;
        await DisconnectAsync();
        client = await GdbClient.ConnectAsync(host, port, timeout);
        await client.ShowActivityAsync(ClientActivity.Watching);
        await client.ContinueAsync();
        return client;
    }

    async Task DisconnectAsync()
    {
        GdbClient? old = client;
        client = null;
        (debugging, ended, stepping) = (false, false, false); // l'émulateur efface les points d'arrêt lui-même
        placed.Clear();
        if (old is not null)
            await old.DisposeAsync();
    }

    static async Task<List<LiveValue>> ReadAllAsync(BasicVariables variables)
    {
        // Les variables se suivent dans la mémoire : une seule lecture pour toutes (le CPC est en pause pendant ce temps)
        await variables.PreloadAsync();
        var values = new List<LiveValue>();
        foreach (ProgramSymbol symbol in variables.Symbols)
            values.Add(new LiveValue(symbol, await variables.DescribeAsync(symbol, CellsShown)));
        return values;
    }
}
