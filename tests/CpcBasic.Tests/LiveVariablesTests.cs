// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using CpcBasic.Core;
using CpcBasic.Remote;

namespace CpcBasic.Tests;

/// <summary>D279 : suivi des variables en direct, le moteur du panneau de l'éditeur.</summary>
public class LiveVariablesTests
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

    static LiveVariables Follow(FakeGdbServer server) => new(port: server.Port, timeout: TimeSpan.FromSeconds(10));

    static string? Value(LiveSnapshot snapshot, string name) => snapshot.Values.Single(v => v.Symbol.Shown == name).Text;

    [Fact]
    public async Task Les_valeurs_se_lisent_pendant_que_le_programme_tourne()
    {
        CompileResult compiled = Compile();
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled) };
        await using LiveVariables live = Follow(server);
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
        await using LiveVariables live = Follow(server);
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
        await using LiveVariables live = Follow(server);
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
        LiveVariables live;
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
        await using LiveVariables live = Follow(server);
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
}
