// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CpcBasic.Tests;

/// <summary>
/// Faux émulateur pour les tests de CpcBasic.Remote (D278) : le protocole de GDB sur un vrai port TCP, avec une mémoire et
/// des registres simples. Comme rusty-cpc : arrêté à la connexion, sourd à tout sauf à la pause quand il tourne.
/// </summary>
internal sealed class FakeGdbServer : IAsyncDisposable
{
    readonly TcpListener listener;
    readonly Task serving;
    NetworkStream? stream;

    /// <summary>Mémoire vue par le Z80 ; la mémoire vive à plat (à partir de &amp;10000) est Ram.</summary>
    public byte[] Cpu = new byte[0x10000];
    public byte[] Ram = new byte[0x10000];
    public byte[] Registers = new byte[28];

    /// <summary>Messages reçus, et « PAUSE » pour l'octet 3.</summary>
    public readonly List<string> Received = [];

    /// <summary>Abîme la prochaine réponse à un message qui commence ainsi.</summary>
    public string? Corrupt;

    /// <summary>Ne répond jamais aux messages qui commencent ainsi.</summary>
    public string? Silent;

    /// <summary>Envoie les réponses octet par octet.</summary>
    public bool Fragmented;

    /// <summary>Réponse à l'octet de pause ; un point d'arrêt a pu être atteint juste avant.</summary>
    public string PauseReply = "S02";

    public volatile bool Running;

    /// <summary>Points d'arrêt posés (Z0), et dernière activité annoncée (« monitor debug ... »).</summary>
    public readonly SortedSet<int> Breaks = [];
    public string? Activity;

    /// <summary>Appelé quand le CPC repart ; rend la raison d'un arrêt immédiat, ou null s'il tourne.</summary>
    public Func<string?>? Continued;

    /// <summary>Après « monitor reset ».</summary>
    public Action? Reset;

    public int PC
    {
        get => Registers[10] | Registers[11] << 8;
        set => (Registers[10], Registers[11]) = ((byte)value, (byte)(value >> 8));
    }

    /// <summary>L'invite Ready d'un 6128 : Z80 dans la ROM basse, et la boucle du BASIC dans la pile.</summary>
    public void GoToPrompt()
    {
        PC = 0x1CE1;
        (Registers[8], Registers[9]) = (0xF0, 0xBF);                     // SP
        (Registers[20], Registers[21]) = (0x85, 0x7F);                   // BC'
        (Ram[0xBFF4], Ram[0xBFF5]) = (0xB2, 0xC0);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <param name="port">0 : un port libre.</param>
    public FakeGdbServer(int port = 0)
    {
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        serving = Task.Run(ServeAsync);
    }

    /// <summary>Le CPC qui tourne s'arrête de lui-même (point d'arrêt).</summary>
    public async Task StopAsync(string reply)
    {
        Running = false;
        await SendAsync(reply);
    }

    /// <summary>Attend que le CPC tourne : le protocole ne confirme pas la reprise, elle peut arriver un peu après.</summary>
    public async Task RunsAsync()
    {
        for (int i = 0; i < 500 && !Running; i++)
            await Task.Delay(10);
        Assert.True(Running);
    }

    public static string Compress(string text)
    {
        var result = new StringBuilder();
        for (int i = 0; i < text.Length;)
        {
            int run = 1;
            while (i + run < text.Length && text[i + run] == text[i] && run < 90)
                run++;
            int repeat = run - 1;
            while (repeat > 0 && (char)(repeat + 29) is '#' or '$' or '+' or '-')
                repeat--;
            if (repeat >= 3)
                result.Append(text[i]).Append('*').Append((char)(repeat + 29));
            else
                result.Append(text[i], repeat + 1);
            i += repeat + 1;
        }
        return result.ToString();
    }

    static string Sum(string text) => (text.Sum(c => c) & 0xFF).ToString("x2");

    async Task SendAsync(string text, bool corrupt = false)
    {
        string packed = Compress(text);
        byte[] bytes = Encoding.Latin1.GetBytes($"${packed}#{(corrupt ? Sum(packed + "!") : Sum(packed))}");
        if (!Fragmented)
        {
            await stream!.WriteAsync(bytes);
            return;
        }
        foreach (byte b in bytes)
        {
            await stream!.WriteAsync(new[] { b });
            await Task.Yield();
        }
    }

    async Task ServeAsync()
    {
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            client.NoDelay = true;
            stream = client.GetStream();
            var one = new byte[1];
            async Task<int> Next() => await stream.ReadAsync(one) == 0 ? -1 : one[0];

            for (int c = await Next(); c >= 0; c = await Next())
            {
                if (c == 3)
                {
                    Received.Add("PAUSE");
                    if (Running)
                        await StopAsync(PauseReply);
                    continue;
                }
                if (c != '$')
                    continue;
                var text = new StringBuilder();
                while ((c = await Next()) != '#' && c >= 0)
                    text.Append((char)c);
                string sum = $"{(char)await Next()}{(char)await Next()}";
                string message = text.ToString();
                if (Running || sum != Sum(message))
                    return;                                  // comme rusty-cpc : connexion coupée
                Received.Add(message);
                await stream.WriteAsync("+"u8.ToArray());
                if (Silent is not null && message.StartsWith(Silent))
                    continue;
                bool corrupt = Corrupt is not null && message.StartsWith(Corrupt);
                foreach (string reply in Answer(message))
                    await SendAsync(reply, corrupt);
                if (message == "D")
                    return;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
    }

    IEnumerable<string> Answer(string message)
    {
        if (message == "?")
            return ["T05thread:01;"];
        if (message == "g")
            return [Convert.ToHexStringLower(Registers)];
        if (message[0] == 'G')
        {
            Registers = Convert.FromHexString(message[1..]);
            return ["OK"];
        }
        if (message[0] is 'm' or 'M')
        {
            string[] parts = message[1..].Split(',', ':');
            int address = Convert.ToInt32(parts[0], 16), length = Convert.ToInt32(parts[1], 16);
            if (address + length > 0x20000)
                return ["E0e"];
            byte[] memory = address >= 0x10000 ? Ram : Cpu;
            address &= 0xFFFF;
            if (message[0] == 'm')
                return [Convert.ToHexStringLower(memory, address, length)];
            Convert.FromHexString(parts[2]).CopyTo(memory, address);
            return ["OK"];
        }
        if (message.StartsWith("Z0,"))
            Breaks.Add(Convert.ToInt32(message.Split(',')[1], 16));
        if (message.StartsWith("z0,"))
            Breaks.Remove(Convert.ToInt32(message.Split(',')[1], 16));
        if (message[0] is 'Z' or 'z' or 'D')
            return ["OK"];
        if (message == "vCont;s:1")
            return ["S05"];
        if (message == "vCont;c:1")
        {
            Running = true;
            if (Continued?.Invoke() is not string stop)
                return [];
            Running = false;
            return [stop];
        }
        if (message.StartsWith("qRcmd,") && Encoding.UTF8.GetString(Convert.FromHexString(message[6..])) is string command
            && (command == "reset" || command.StartsWith("debug ")))
        {
            if (command == "reset")
                Reset?.Invoke();
            else
                Activity = command[6..];
            return ["OK"];
        }
        if (message == "qRcmd," + Convert.ToHexStringLower("state"u8))
            return ["O" + Convert.ToHexStringLower("mode=1\n"u8), "O" + Convert.ToHexStringLower("crtc=[]\n"u8), "OK"];
        return [""];
    }

    public async ValueTask DisposeAsync()
    {
        listener.Stop();
        stream?.Dispose();
        await serving;
    }
}
