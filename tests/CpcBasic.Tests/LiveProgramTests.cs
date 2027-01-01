// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using CpcBasic.Core;
using CpcBasic.Core.Codegen;
using CpcBasic.Remote;

namespace CpcBasic.Tests;

/// <summary>D279 : suivi des variables en direct, le moteur du panneau de l'éditeur.</summary>
public class LiveProgramTests
{
    const string Source = "10 DIM T(2,3), N$(2) : SCORE=12 : A$=\"BON\"+\"JOUR\" : X!=2.5 : T(1,2)=7 : N$(1)=\"UN\"+\"!\"";

    static CompileResult Compile(string source = Source) => Compiler.CompileToDisk(source, "ESSAI");

    static byte[] MemoryAfter(CompileResult compiled)
    {
        var cpu = new MiniZ80 { WindowWidth = 80 };
        cpu.Load(compiled.Program!.Code, compiled.Start);
        cpu.Memory[0xBB18] = 0xC9;
        cpu.Call(compiled.Start);
        return cpu.Memory;
    }

    static LiveProgram Follow(FakeGdbServer server) => new(port: server.Port, timeout: TimeSpan.FromSeconds(10));

    static string? Value(LiveSnapshot snapshot, string name) => snapshot.Values.Single(v => v.Symbol.Shown == name).Text;

    [Fact]
    public async Task Les_valeurs_se_lisent_pendant_que_le_programme_tourne()
    {
        CompileResult compiled = Compile();
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled) };
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);

        LiveSnapshot first = await live.RefreshAsync();
        Assert.Equal(LiveState.Running, first.State);
        Assert.Equal("12", Value(first, "SCORE"));
        Assert.Equal("\"BONJOUR\"", Value(first, "A$"));
        Assert.Equal("2.5", Value(first, "X!"));
        Assert.Equal("(2, 3) 0, 0, 0, 0, 0, 0, 7, 0, 0, 0, 0, 0", Value(first, "T()"));
        Assert.Equal("(2) \"\", \"UN!\", \"\"", Value(first, "N$()"));
        await server.RunsAsync();

        server.Ram[compiled.Program!.Addresses!["SCORE"]] = 13;
        Assert.Equal("13", Value(await live.RefreshAsync(), "SCORE"));
        await server.RunsAsync();
    }

    [Fact]
    public async Task La_pause_est_gardee_entre_deux_lectures()
    {
        CompileResult compiled = Compile();
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled) };
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        await live.RefreshAsync();

        Assert.False(await live.TogglePauseAsync());
        Assert.Equal(LiveState.Paused, (await live.RefreshAsync()).State);
        Assert.False(server.Running);
        Assert.Equal("SCORE = 99", await live.AssignAsync("SCORE%=99"));
        Assert.False(server.Running);
        Assert.Equal("99", Value(await live.RefreshAsync(), "SCORE"));

        Assert.True(await live.TogglePauseAsync());
        Assert.Equal("T(2, 3) = -1", await live.AssignAsync(" t( 2, 3 ) = -1 "));
        await server.RunsAsync();
        Assert.EndsWith("-1", Value(await live.RefreshAsync(), "T()"));
    }

    [Fact]
    public async Task Un_autre_programme_en_memoire_ne_montre_rien_et_n_est_pas_change()
    {
        CompileResult other = Compile("10 A=1");
        await using var server = new FakeGdbServer { Ram = MemoryAfter(other) };
        byte[] before = (byte[])server.Ram.Clone();
        await using LiveProgram live = Follow(server);
        Assert.Equal(LiveState.NoProgram, (await live.RefreshAsync()).State);
        Assert.Empty(server.Received);                    // rien à suivre : pas de connexion

        CompileResult compiled = Compile();
        live.SetProgram(compiled);
        LiveSnapshot snapshot = await live.RefreshAsync();
        Assert.Equal(LiveState.NotLoaded, snapshot.State);
        Assert.Empty(snapshot.Values);
        await Assert.ThrowsAsync<ArgumentException>(() => live.AssignAsync("SCORE=1"));
        Assert.Equal(before, server.Ram);
        await server.RunsAsync();

        Assert.Equal(0x4000, await live.InjectAsync());
        snapshot = await live.RefreshAsync();
        Assert.Equal(LiveState.Running, snapshot.State);
        Assert.Equal("0", Value(snapshot, "SCORE"));
        Assert.Equal("pas encore créé (DIM)", Value(snapshot, "T()"));
        foreach (string wrong in new[] { "SCORE", "SCORE=", "SCORE=ABC", "SCORE=99999", "RIEN=1", "A$=1", "T(0,0)=1", "T(0=1" })
            await Assert.ThrowsAsync<ArgumentException>(() => live.AssignAsync(wrong));
        await server.RunsAsync();

        live.SetProgram(null);                            // le programme a maintenant des erreurs
        Assert.Equal(LiveState.NoProgram, (await live.RefreshAsync()).State);
    }

    [Fact]
    public async Task L_emulateur_relance_est_retrouve()
    {
        CompileResult compiled = Compile();
        int port;
        LiveProgram live;
        await using (var server = new FakeGdbServer { Ram = MemoryAfter(compiled) })
        {
            port = server.Port;
            live = Follow(server);
            live.SetProgram(compiled);
            Assert.Equal(LiveState.Running, (await live.RefreshAsync()).State);
        }
        LiveSnapshot lost = await live.RefreshAsync();
        Assert.Equal(LiveState.NoEmulator, lost.State);
        Assert.NotNull(lost.Error);
        await Assert.ThrowsAsync<GdbException>(() => live.TogglePauseAsync());

        await using var again = new FakeGdbServer(port) { Ram = MemoryAfter(compiled) };
        Assert.Equal(LiveState.Running, (await live.RefreshAsync()).State);
        await live.DisposeAsync();
        Assert.Equal("D", again.Received[^1]);
        Assert.Equal(LiveState.NoProgram, (await live.RefreshAsync()).State);   // fermé : ne se reconnecte pas
    }

    [Fact]
    public async Task Des_appels_croises_passent_l_un_apres_l_autre()
    {
        CompileResult compiled = Compile();
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled), Fragmented = true };
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        List<Task> calls = [];
        for (int i = 1; i <= 10; i++)
        {
            calls.Add(live.RefreshAsync());
            calls.Add(live.AssignAsync($"SCORE={i}"));
        }
        await Task.WhenAll(calls);
        Assert.Equal("10", Value(await live.RefreshAsync(), "SCORE"));
    }

    // ---------- Débogage (D280) ----------

    const string Steps = "10 A=1\n20 REM rien\n30 GOSUB 100\n40 PRINT A : B=2\n50 DATA 5\n100 A=A+1\n110 RETURN";

    static int At(CompileResult compiled, int line) => compiled.Program!.Lines.Single(l => l.Line == line).Address;

    static FakeGdbServer Loaded(CompileResult compiled) => new() { Ram = MemoryAfter(compiled) };

    // Le CPC repart de l'invite et le programme, lancé, s'arrête à ce point d'arrêt
    static void StopsAt(FakeGdbServer server, int address) => server.Continued = () =>
    {
        if (!server.Breaks.Contains(address))
            return null;
        server.PC = address;
        return "T05swbreak:;";
    };

    [Fact]
    public void Chaque_ligne_qui_fait_quelque_chose_a_son_adresse()
    {
        CompileResult compiled = Compile(Steps);
        IReadOnlyList<LineAddress> lines = compiled.Program!.Lines;
        Assert.Equal(new[] { 1, 3, 4, 6, 7 }, lines.Select(l => l.Line));
        Assert.Equal(lines.Select(l => l.Address).Order(), lines.Select(l => l.Address));
        Assert.Equal(compiled.Start, lines[0].Address);
        Assert.Contains(compiled.Start + compiled.Program.InstructionSize, compiled.Program.EndAddresses);
    }

    [Fact]
    public async Task Lancer_sans_debogage_attend_l_invite_et_ne_pose_rien()
    {
        CompileResult compiled = Compile(Steps);
        await using var server = new FakeGdbServer();
        int boots = 0;
        server.Reset = () => server.Continued = () => { if (++boots == 3) server.GoToPrompt(); return null; };
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        await live.SetBreakLinesAsync([1]);
        await live.RunAsync(debug: false);
        await server.RunsAsync();

        Assert.True(boots >= 3);
        Assert.Empty(server.Breaks);
        Assert.Equal("off", server.Activity);
        Assert.Equal(compiled.Program!.Code, server.Ram.AsSpan(compiled.Start, compiled.Program.Code.Length).ToArray());
        byte[] stub = server.Ram.AsSpan(server.PC, 20).ToArray();       // RST 3 vers le programme, ROM débranchées
        Assert.Equal(0xDF, stub[14]);
        Assert.Equal(server.PC + 17, stub[15] | stub[16] << 8);
        Assert.Equal(compiled.Start, stub[17] | stub[18] << 8);
        Assert.Equal(0xFF, stub[19]);
    }

    [Fact]
    public async Task Le_lancement_ne_profite_pas_d_une_interruption()
    {
        await using var server = new FakeGdbServer();
        int boots = 0;
        server.Reset = () => server.Continued = () =>
        {
            server.GoToPrompt();
            if (++boots < 4)
                (server.Registers[2], server.Registers[3]) = (0x85, 0x7F);      // BC et BC' échangés
            else
                (server.Registers[2], server.Registers[3]) = (0, 0);
            return null;
        };
        await using LiveProgram live = Follow(server);
        live.SetProgram(Compile(Steps));
        await live.RunAsync(debug: false);
        Assert.True(boots >= 4);
    }

    [Fact]
    public async Task Arreter_abandonne_un_lancement_qui_attend()
    {
        await using var server = new FakeGdbServer();                    // n'arrive jamais à l'invite (menu d'un CPC Plus)
        await using LiveProgram live = Follow(server);
        live.SetProgram(Compile(Steps));
        Task run = live.RunAsync(debug: true);
        await Task.Delay(300);
        await live.StopAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => run);
        await server.RunsAsync();
        Assert.Equal("off", server.Activity);
    }

    [Fact]
    public async Task Avec_debogage_le_CPC_s_arrete_a_la_ligne_puis_a_la_fin()
    {
        CompileResult compiled = Compile(Steps);
        await using var server = new FakeGdbServer();
        server.Reset = server.GoToPrompt;
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        StopsAt(server, At(compiled, 4));
        await live.SetBreakLinesAsync([4]);
        await live.RunAsync(debug: true);
        for (int i = 0; i < 500 && !live.HasStopped(); i++)
            await Task.Delay(10);

        LiveSnapshot snapshot = await live.RefreshAsync();
        Assert.Equal((LiveState.Paused, true, 4), (snapshot.State, snapshot.Debugging, snapshot.Line));
        Assert.Equal(("on", false), (server.Activity, server.Running));
        Assert.Equal(compiled.Program!.EndAddresses.Append(At(compiled, 4)).Order(), server.Breaks);

        await live.SetBreakLinesAsync([2]);                              // REM : la ligne suivante
        Assert.Contains(At(compiled, 3), server.Breaks);
        Assert.DoesNotContain(At(compiled, 4), server.Breaks);

        int end = compiled.Start + compiled.Program.InstructionSize;
        StopsAt(server, end);
        await live.TogglePauseAsync();
        snapshot = await live.RefreshAsync();
        Assert.Equal((LiveState.Ended, null), (snapshot.State, snapshot.Line));
        Assert.Equal("end", server.Activity);
        await Assert.ThrowsAsync<ArgumentException>(live.StepLineAsync);

        await live.TogglePauseAsync();                                   // continuer : le débogage est fini
        await server.RunsAsync();
        Assert.Empty(server.Breaks);
        Assert.Equal("off", server.Activity);
    }

    [Fact]
    public async Task Le_pas_s_arrete_a_la_ligne_suivante_meme_si_elle_tarde()
    {
        CompileResult compiled = Compile(Steps);
        await using FakeGdbServer server = Loaded(compiled);
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        await live.RefreshAsync();
        await Assert.ThrowsAsync<ArgumentException>(live.StepLineAsync);   // il tourne
        await live.TogglePauseAsync();

        StopsAt(server, At(compiled, 6));
        await live.StepLineAsync();
        Assert.Equal(6, (await live.RefreshAsync()).Line);
        Assert.Equal(compiled.Program!.EndAddresses.Order(), server.Breaks);

        server.Continued = null;                                         // INPUT : la ligne dure
        await live.StepLineAsync();
        Assert.Equal(LiveState.Running, (await live.RefreshAsync()).State);
        Assert.Contains(At(compiled, 7), server.Breaks);                 // les lectures n'annulent pas le pas
        await server.RunsAsync();
        server.PC = At(compiled, 7);
        await server.StopAsync("T05swbreak:;");
        Assert.Equal(7, (await live.RefreshAsync()).Line);
        Assert.Equal(compiled.Program.EndAddresses.Order(), server.Breaks);
    }

    [Fact]
    public async Task Dans_une_routine_la_ligne_est_celle_qui_l_appelle()
    {
        CompileResult compiled = Compile(Steps);
        await using FakeGdbServer server = Loaded(compiled);
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        await live.RefreshAsync();
        await live.TogglePauseAsync();
        byte[] code = compiled.Program!.Code;
        int call = Enumerable.Range(At(compiled, 4) - compiled.Start, 30).First(i => code[i] == 0xCD) + compiled.Start;
        server.PC = 0xBB5A;
        (server.Registers[8], server.Registers[9]) = (0x00, 0xBF);
        new byte[] { 0x01, 0x40, (byte)(call + 3), (byte)((call + 3) >> 8) }.CopyTo(server.Ram, 0xBF00);   // d'abord une donnée
        Assert.Equal(4, (await live.RefreshAsync()).Line);
    }

    [Fact]
    public async Task Un_autre_programme_met_fin_au_debogage()
    {
        CompileResult compiled = Compile(Steps);
        await using FakeGdbServer server = Loaded(compiled);
        await using LiveProgram live = Follow(server);
        live.SetProgram(compiled);
        await live.RefreshAsync();
        await live.TogglePauseAsync();
        StopsAt(server, At(compiled, 3));
        await live.StepLineAsync();
        Assert.NotEmpty(server.Breaks);

        live.SetProgram(Compile(Steps));                                 // le même, recompilé : rien ne change
        Assert.True((await live.RefreshAsync()).Debugging);
        live.SetProgram(Compile());
        LiveSnapshot snapshot = await live.RefreshAsync();
        Assert.Equal((LiveState.NotLoaded, false), (snapshot.State, snapshot.Debugging));
        Assert.Empty(server.Breaks);
    }
}
