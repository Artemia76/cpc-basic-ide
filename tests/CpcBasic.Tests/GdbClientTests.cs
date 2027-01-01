// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System.Diagnostics;
using CpcBasic.Remote;

namespace CpcBasic.Tests;

/// <summary>D278 : dialogue avec un émulateur par le protocole de GDB.</summary>
public class GdbClientTests
{
    static Task<GdbClient> Connect(FakeGdbServer server, double seconds = 5) =>
        GdbClient.ConnectAsync(port: server.Port, timeout: TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task Les_registres_se_lisent_et_se_changent()
    {
        await using var server = new FakeGdbServer();
        for (int i = 0; i < 28; i++)
            server.Registers[i] = (byte)(i + 1);
        server.Registers[12] = server.Registers[13] = 0;      // PC : 4 octets, les deux derniers à 0
        await using GdbClient client = await Connect(server);

        CpcRegisters registers = await client.ReadRegistersAsync();
        Assert.Equal(0x0201, registers.AF);
        Assert.Equal(0x0A09, registers.SP);
        Assert.Equal(0x0C0B, registers.PC);
        Assert.Equal(0x100F, registers.IX);                   // juste après les 4 octets de PC
        Assert.Equal(0x1C1B, registers.IR);
        Assert.Equal(0x1C, registers["i"]);
        Assert.Equal(0x1B, registers["R"]);

        registers["HL"] = 0x1234;
        registers["B"] = 0xFF;
        await client.WriteRegistersAsync(registers);
        Assert.Equal([0x34, 0x12], server.Registers[6..8]);
        Assert.Equal([0x03, 0xFF], server.Registers[2..4]);   // C n'a pas bougé
        Assert.Equal(0x1C, server.Registers[27]);
    }

    [Fact]
    public void Un_registre_inconnu_ou_une_valeur_trop_grande_sont_refuses()
    {
        var registers = new CpcRegisters();
        Assert.Throws<ArgumentException>(() => registers["S"]);
        Assert.Throws<ArgumentException>(() => registers["X"]);
        Assert.Throws<ArgumentException>(() => registers["A"] = 256);
        Assert.Throws<ArgumentException>(() => registers["HL"] = 65536);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Une_grande_zone_fait_l_aller_et_retour(bool fragmented)
    {
        await using var server = new FakeGdbServer { Fragmented = fragmented };
        await using GdbClient client = await Connect(server, 20);
        // Zéros et répétitions de toutes les longueurs : les réponses sont compressées
        var bytes = new List<byte>();
        for (int run = 1; bytes.Count < 5000; run++)
            bytes.AddRange(Enumerable.Repeat((byte)(run * 17), run));

        await client.WriteRamAsync(0x4000, bytes.ToArray());
        Assert.Equal(bytes, await client.ReadRamAsync(0x4000, bytes.Count));
        Assert.Equal(bytes, server.Ram[0x4000..(0x4000 + bytes.Count)]);
        Assert.All(server.Cpu, b => Assert.Equal(0, b));      // mémoire vive, pas la vue du Z80
    }

    [Fact]
    public async Task Une_adresse_refusee_ne_coupe_pas_la_connexion()
    {
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        await Assert.ThrowsAsync<GdbException>(() => client.ReadMemoryAsync(0x1FFFF, 2));
        Assert.True(client.IsConnected);
        Assert.Single(await client.ReadMemoryAsync(0x1FFFF, 1));
    }

    [Fact]
    public async Task Une_somme_fausse_ferme_la_connexion()
    {
        await using var server = new FakeGdbServer { Corrupt = "g" };
        await using GdbClient client = await Connect(server);
        await Assert.ThrowsAsync<GdbException>(() => client.ReadRegistersAsync());
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Un_emulateur_muet_est_signale_apres_le_delai()
    {
        await using var server = new FakeGdbServer { Silent = "g" };
        await using GdbClient client = await Connect(server, 0.3);
        var watch = Stopwatch.StartNew();
        GdbException error = await Assert.ThrowsAsync<GdbException>(() => client.ReadRegistersAsync());
        Assert.Contains("n'a pas répondu", error.Message);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.2, 10);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Sans_emulateur_le_message_dit_comment_le_lancer()
    {
        int port;
        await using (var closed = new FakeGdbServer())
        {
            port = closed.Port;
            await (await Connect(closed)).DisposeAsync();
        }
        GdbException error = await Assert.ThrowsAsync<GdbException>(() => GdbClient.ConnectAsync(port: port));
        Assert.Contains($"--gdb {port}", error.Message);
    }

    [Fact]
    public async Task Une_lecture_pendant_la_marche_fait_pause_puis_repart()
    {
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        await client.ContinueAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadRegistersAsync());

        await client.WithPausedAsync(() => client.ReadRegistersAsync());
        Assert.True(client.IsRunning);
        // Une erreur pendant le travail fait repartir aussi
        await Assert.ThrowsAsync<GdbException>(() => client.WithPausedAsync(() => client.ReadMemoryAsync(0x20000, 1)));
        Assert.True(client.IsRunning);

        await client.PauseAsync();
        Assert.Equal(["?", "vCont;c:1", "PAUSE", "g", "vCont;c:1", "PAUSE", "m20000,1", "vCont;c:1", "PAUSE"], server.Received);
    }

    [Fact]
    public async Task Un_point_d_arret_atteint_pendant_la_pause_laisse_le_CPC_arrete()
    {
        await using var server = new FakeGdbServer { PauseReply = "T05thread:01;swbreak:;" };
        await using GdbClient client = await Connect(server);
        await client.ContinueAsync();
        StopEvent? reached = null;
        await client.WithPausedAsync(() => client.ReadRegistersAsync(), stop => reached = stop);
        Assert.Equal(StopReason.Breakpoint, reached?.Reason);
        Assert.False(client.IsRunning);
    }

    [Theory]
    [InlineData("T05thread:01;swbreak:;", StopReason.Breakpoint, null)]
    [InlineData("T05thread:01;watch:4a48;", StopReason.Write, 0x4A48)]
    [InlineData("T05thread:01;rwatch:c000;", StopReason.Read, 0xC000)]
    [InlineData("T05thread:01;awatch:10;", StopReason.Access, 0x10)]
    public async Task L_attente_d_un_arret_se_reprend_apres_un_abandon(string reply, StopReason reason, int? address)
    {
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        await client.AddBreakAsync(BreakKind.Execute, 0x4000);
        await client.AddBreakAsync(BreakKind.Write, 0x4A48, 2);
        await client.RemoveBreakAsync(BreakKind.Access, 0x10);
        Assert.Equal(["?", "Z0,4000,1", "Z2,4a48,2", "z4,10,1"], server.Received);

        await client.ContinueAsync();
        using (var abandon = new CancellationTokenSource(50))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitForStopAsync(abandon.Token));
        Assert.True(client.IsRunning && client.IsConnected);

        Task<StopEvent> wait = client.WaitForStopAsync();
        await server.StopAsync(reply);
        Assert.Equal(new StopEvent(reason, address), await wait);
        Assert.False(client.IsRunning);
    }

    [Fact]
    public async Task Les_commandes_de_l_emulateur_rendent_leur_texte()
    {
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        Assert.Equal("mode=1\ncrtc=[]\n", await client.MonitorAsync("state"));
        await Assert.ThrowsAsync<GdbException>(() => client.MonitorAsync("danse"));
        Assert.Equal(StopReason.Stopped, (await client.StepAsync()).Reason);
    }

    [Fact]
    public async Task Fermer_pendant_la_marche_se_detache_proprement()
    {
        await using var server = new FakeGdbServer();
        GdbClient client = await Connect(server);
        await client.ContinueAsync();
        await client.DisposeAsync();
        Assert.Equal("D", server.Received[^1]);
        Assert.False(client.IsConnected);
    }
}
