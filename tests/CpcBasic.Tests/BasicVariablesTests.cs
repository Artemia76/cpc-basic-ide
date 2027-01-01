// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using CpcBasic.Core;
using CpcBasic.Core.Codegen;
using CpcBasic.Core.Editing;
using CpcBasic.Core.Language;
using CpcBasic.Remote;

namespace CpcBasic.Tests;

/// <summary>
/// D278 : variables d'un programme lues par leur nom dans la mémoire d'un émulateur. Le programme tourne vraiment (MiniZ80),
/// puis sa mémoire est donnée au faux serveur.
/// </summary>
public class BasicVariablesTests
{
    const string Source = """
        10 BYTE B, TB : LONG L, TL
        20 DIM T(2, 3), TB(4), TL(2), N$(2), R!(2)
        30 B=200 : E=-5 : L=-100000 : X!=3.25 : A$="BON"+"JOUR" : V$="" : SCORE%=12
        40 T(1,2)=77 : TB(3)=250 : TL(1)=70000 : N$(2)="FIN"+"!" : R!(1)=-0.5
        50 IF E=1 THEN DIM Z(5)
        """;

    static CompileResult Compile(string source, CompilerOptions? options = null)
    {
        CompileResult result = Compiler.CompileToDisk(source, "ESSAI", options);
        Assert.True(result.Success, string.Join(" / ", result.Diagnostics.Select(d => d.Message)));
        return result;
    }

    static byte[] MemoryAfter(CompileResult compiled)
    {
        var cpu = new MiniZ80 { WindowWidth = 80 };
        cpu.Load(compiled.Program!.Code, compiled.Start);
        cpu.Memory[0xBB18] = 0xC9;
        cpu.Call(compiled.Start);
        return cpu.Memory;
    }

    static Task<GdbClient> Connect(FakeGdbServer server) =>
        GdbClient.ConnectAsync(port: server.Port, timeout: TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData(0x4000)]
    [InlineData(0x2900)]
    public async Task Chaque_type_se_lit_par_son_nom(int start)
    {
        CompileResult compiled = Compile(Source, new CompilerOptions(ProgramStart: start));
        Assert.Equal(start, compiled.Start);
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled) };
        await using GdbClient client = await Connect(server);
        var variables = new BasicVariables(client, compiled);
        Assert.True(await variables.IsLoadedAsync());

        Task<object> Value(string name) => variables.ReadAsync(variables.Find(name, false), []);
        Task<object> Cell(string name, params int[] indexes) => variables.ReadAsync(variables.Find(name, true), indexes);

        Assert.Equal(200, await Value("B"));
        Assert.Equal(-5, await Value("e"));
        Assert.Equal(-100000, await Value("L"));
        Assert.Equal(3.25, await Value("X!"));
        Assert.Equal("BONJOUR", await Value("A$"));
        Assert.Equal("", await Value("V$"));
        Assert.Equal(12, await Value("SCORE%"));
        Assert.Equal(12, await Value("SCORE"));

        Assert.Equal(77, await Cell("T", 1, 2));
        Assert.Equal(0, await Cell("T", 2, 1));
        Assert.Equal(250, await Cell("TB", 3));
        Assert.Equal(70000, await Cell("TL", 1));
        Assert.Equal("FIN!", await Cell("N$", 2));
        Assert.Equal(-0.5, await Cell("R!", 1));
        int[]? sizes = await variables.ReadSizesAsync(variables.Find("T", true));
        Assert.Equal([3, 4], sizes!);
        Assert.Equal([0, 0, 0, 250, 0], (await variables.ReadCellsAsync(variables.Find("TB", true), 8))!);
        Assert.Equal(8, (await variables.ReadCellsAsync(variables.Find("T", true), 8))!.Count);
    }

    [Fact]
    public async Task Un_tableau_pas_encore_cree_n_a_pas_de_cases()
    {
        CompileResult compiled = Compile("10 A=1\n20 IF A=2 THEN DIM Z(5)");
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled) };
        await using GdbClient client = await Connect(server);
        var variables = new BasicVariables(client, compiled);
        ProgramSymbol z = variables.Find("Z", true);
        Assert.Null(await variables.ReadSizesAsync(z));
        Assert.Null(await variables.ReadCellsAsync(z, 8));
        await Assert.ThrowsAsync<ArgumentException>(() => variables.ReadAsync(z, [0]));
    }

    [Fact]
    public async Task Les_nombres_se_changent_et_les_valeurs_impossibles_sont_refusees()
    {
        CompileResult compiled = Compile(Source);
        await using var server = new FakeGdbServer { Ram = MemoryAfter(compiled) };
        await using GdbClient client = await Connect(server);
        var variables = new BasicVariables(client, compiled);

        async Task Check(string name, int[] indexes, double value, object expected)
        {
            ProgramSymbol symbol = variables.Find(name, indexes.Length > 0);
            byte[] before = (byte[])server.Ram.Clone();
            await variables.WriteAsync(symbol, indexes, value);
            Assert.Equal(expected, await variables.ReadAsync(symbol, indexes));
            // Rien d'autre n'a bougé
            int address = await variables.AddressOfAsync(symbol, indexes), size = BasicVariables.SizeOf(symbol.Type);
            for (int i = 0; i < before.Length; i++)
                if (i < address || i >= address + size)
                    Assert.Equal(before[i], server.Ram[i]);
        }

        await Check("B", [], 255, 255);
        await Check("E", [], -32768, -32768);
        await Check("E", [], 0xC000, -16384);
        await Check("L", [], -2147483648, int.MinValue);
        await Check("X!", [], -1.5, -1.5);
        await Check("T", [2, 3], 9, 9);
        await Check("TB", [4], 1, 1);
        await Check("TL", [2], -1, -1);

        foreach ((string name, int[] indexes, double value) in new (string, int[], double)[]
                 { ("B", [], 256), ("B", [], -1), ("E", [], 65536), ("E", [], 1.5), ("L", [], 3e9), ("X!", [], 1e300),
                   ("A$", [], 1), ("T", [3, 0], 1), ("T", [0, -1], 1), ("T", [0], 1), ("TB", [5], 1), ("E", [], double.NaN) })
        {
            byte[] before = (byte[])server.Ram.Clone();
            await Assert.ThrowsAsync<ArgumentException>(() => variables.WriteAsync(variables.Find(name, indexes.Length > 0), indexes, value));
            Assert.Equal(before, server.Ram);
        }
    }

    [Fact]
    public async Task Un_nom_ambigu_ou_absent_est_signale()
    {
        CompileResult compiled = Compile("10 A!=1 : A$=\"X\" : A%=2\n20 PRINT A!; A$; A%");
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        var variables = new BasicVariables(client, compiled);
        Assert.Equal(VarType.Real, variables.Find("a!", false).Type);
        Assert.Equal(VarType.Integer, variables.Find("A%", false).Type);
        Assert.Contains("plusieurs", Assert.Throws<ArgumentException>(() => variables.Find("A", false)).Message);
        Assert.Throws<ArgumentException>(() => variables.Find("B", false));
        Assert.Throws<ArgumentException>(() => variables.Find("A!", true));
        Assert.False(await variables.IsLoadedAsync());
    }

    [Fact]
    public void F4_donne_les_adresses_du_debut_de_programme_choisi()
    {
        const string source = "10 A=5:PRINT A";
        var options = new CompilerOptions(ProgramStart: 0x2900);
        int address = Compile(source, options).Program!.Addresses!["A"];
        Assert.InRange(address, 0x2900, 0x3FFF);
        Assert.Equal($"&{address:X4}", Assert.Single(VariableList.Build(source, options)).Address);
    }

    // ---------- Commandes ----------

    static async Task<(bool Ok, string Text)> Execute(GdbClient client, string line, bool interactive = false)
    {
        var output = new StringWriter();
        bool ok = await new RemoteConsole(client, output).ExecuteAsync(RemoteConsole.Split(line), interactive);
        return (ok, output.ToString());
    }

    [Fact]
    public async Task Inject_puis_get_vars_et_let()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cpc basic {Guid.NewGuid():N}.bas");
        File.WriteAllText(path, Source);
        try
        {
            CompileResult compiled = Compile(Source);
            await using var server = new FakeGdbServer();
            await using GdbClient client = await Connect(server);

            (bool ok, string text) = await Execute(client, $"let \"{path}\" E=3");
            Assert.False(ok);                                           // pas encore dans la mémoire
            Assert.Contains("Rien n'a été changé", text);
            Assert.All(server.Ram, b => Assert.Equal(0, b));
            Assert.StartsWith("ATTENTION", (await Execute(client, $"get \"{path}\" E")).Text);

            (ok, text) = await Execute(client, $"inject \"{path}\"");
            Assert.True(ok);
            Assert.Contains("CALL &4000", text);
            byte[] code = compiled.Program!.Code;
            Assert.Equal(code, server.Ram[0x4000..(0x4000 + code.Length)]);

            server.Ram = MemoryAfter(compiled);
            Assert.EndsWith("E = -5", (await Execute(client, $"get \"{path}\" E")).Text.TrimEnd());
            Assert.EndsWith("T(1, 2) = 77", (await Execute(client, $"get \"{path}\" T(1, 2)")).Text.TrimEnd());
            Assert.EndsWith("X! = 2.5", (await Execute(client, $"let \"{path}\" X!=2.5")).Text.TrimEnd());

            text = (await Execute(client, $"vars \"{path}\"")).Text;
            Assert.DoesNotContain("ATTENTION", text);
            Assert.Contains("A$ = \"BONJOUR\"", text);
            Assert.Contains("X! = 2.5", text);
            Assert.Contains("  L = -100000", text);
            Assert.Contains("TB() = (4) 0, 0, 0, 250, 0", text);
            Assert.Contains("Z() = pas encore créé", text);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Registres_et_memoire_au_clavier()
    {
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        Assert.Contains("HL=1234", (await Execute(client, "set HL = #1234")).Text);
        Assert.Equal([0x34, 0x12], server.Registers[6..8]);
        Assert.True((await Execute(client, "write &C000 3E 41 C9")).Ok);
        Assert.Equal([0x3E, 0x41, 0xC9], server.Cpu[0xC000..0xC003]);
        Assert.Equal("&C000  3E 41 C9                                         >A·", (await Execute(client, "read 0xC000 3")).Text.TrimEnd());

        foreach (string wrong in new[] { "set ZZ=1", "set HL", "set HL=70000", "write 0 XYZ", "read", "read -1", "read #20000 1", "danse",
                                         "get absent.bas A", "step 0", "break #4000" })
            Assert.False((await Execute(client, wrong)).Ok, wrong);
        Assert.True(client.IsConnected);
        Assert.False((await Execute(client, "break #10000", interactive: true)).Ok);
    }

    [Fact]
    public async Task Une_suite_de_commandes_annonce_le_point_d_arret()
    {
        await using var server = new FakeGdbServer();
        await using GdbClient client = await Connect(server);
        var output = new StringWriter();
        var input = new SlowReader();
        Task run = new RemoteConsole(client, output).RunInteractiveAsync(input);
        input.Type("break #4000");
        input.Type("continue");
        await Until(() => server.Running);
        await server.StopAsync("T05thread:01;swbreak:;");
        await Until(() => output.ToString().Contains("Point d'arrêt atteint."));
        input.Type("breaks");
        input.Type("delete all");
        input.Type("continue");
        input.Type("regs");                     // pendant la marche : pause, lecture, reprise
        input.Type("quit");
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        await server.RunsAsync();               // la dernière reprise n'est pas confirmée : sans attendre, Received change encore
        Assert.Contains("&4000  exécution", output.ToString());
        Assert.Equal(["?", "Z0,4000,1", "vCont;c:1", "g", "z0,4000,1", "vCont;c:1", "PAUSE", "g", "vCont;c:1"], server.Received);
    }

    static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    sealed class SlowReader : TextReader
    {
        readonly System.Collections.Concurrent.BlockingCollection<string> lines = [];
        public void Type(string line) => lines.Add(line);
        public override string? ReadLine() => lines.Take();
    }
}
