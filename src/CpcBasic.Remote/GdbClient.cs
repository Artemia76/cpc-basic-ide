// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace CpcBasic.Remote;

/// <summary>L'émulateur a refusé une demande, ou la connexion ne peut plus servir (GdbClient.IsConnected le dit).</summary>
public class GdbException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Ce qui peut arrêter le CPC : une adresse exécutée, ou une zone de mémoire écrite, lue, ou les deux.</summary>
public enum BreakKind
{
    Execute = 0,
    Write = 2,
    Read = 3,
    Access = 4
}

/// <summary>Pourquoi le CPC s'est arrêté.</summary>
public enum StopReason
{
    /// <summary>Arrêt simple : connexion ou pas à pas.</summary>
    Stopped,
    /// <summary>PauseAsync.</summary>
    Paused,
    Breakpoint,
    Write,
    Read,
    Access
}

/// <summary>Ce que fait le client, pour le pictogramme de rusty-cpc (D280).</summary>
public enum ClientActivity
{
    /// <summary>Il regarde seulement : aucun pictogramme quand le CPC tourne.</summary>
    Watching,
    /// <summary>Il débogue (l'état d'un client qui n'annonce rien).</summary>
    Debugging,
    /// <summary>Le programme débogué est terminé.</summary>
    Ended
}

/// <param name="Address">Zone surveillée : l'adresse lue ou écrite. Sinon null (voir PC).</param>
public sealed record StopEvent(StopReason Reason, int? Address = null);

/// <summary>
/// Dialogue avec un émulateur par le protocole de GDB sur TCP (D278), par exemple rusty-cpc lancé avec --gdb 6128.
/// Se connecter met le CPC en pause ; se déconnecter efface les points d'arrêt et le fait repartir. Les registres et la
/// mémoire ne se lisent qu'à l'arrêt : WithPausedAsync fait la pause et la reprise si besoin.
/// Adresses : de 0 à &amp;FFFF, ce que voit le Z80 (ROM comprises) ; à partir de PhysicalRam, toujours la mémoire vive.
/// Un seul appel à la fois : la classe n'est pas faite pour plusieurs fils d'exécution.
/// </summary>
public sealed class GdbClient : IAsyncDisposable
{
    /// <summary>Port proposé, le même que dans la documentation de rusty-cpc.</summary>
    public const int DefaultPort = 6128;

    /// <summary>Début de la mémoire vive vue à plat : l'écran (&amp;C000) est en PhysicalRam + &amp;C000.</summary>
    public const int PhysicalRam = 0x10000;

    /// <summary>Octets de mémoire par message : le tampon de l'émulateur fait 4096 caractères.</summary>
    const int Chunk = 1024;

    readonly TcpClient tcp;
    readonly NetworkStream stream;
    readonly TimeSpan timeout;

    // Octets reçus et pas encore lus. Gardés d'un appel à l'autre : une attente abandonnée ne perd rien.
    readonly byte[] buffer = new byte[8192];
    int bufferAt, bufferEnd;

    // Message en cours de réception
    enum Part { Outside, Body, FirstDigit, SecondDigit }
    Part part;
    readonly StringBuilder body = new();
    char firstDigit;
    string? early;      // message déjà reçu par HasStopped, pas encore lu

    GdbClient(TcpClient tcp, TimeSpan timeout)
    {
        this.tcp = tcp;
        this.timeout = timeout;
        stream = tcp.GetStream();
    }

    /// <summary>Vrai tant que la connexion peut servir.</summary>
    public bool IsConnected { get; private set; } = true;

    /// <summary>Vrai entre ContinueAsync et l'arrêt suivant.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Se connecte ; le CPC est alors en pause.</summary>
    /// <param name="timeout">Attente la plus longue d'une réponse (3 secondes par défaut).</param>
    public static async Task<GdbClient> ConnectAsync(string host = "127.0.0.1", int port = DefaultPort,
                                                     TimeSpan? timeout = null, CancellationToken cancel = default)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(3);
        string absent = $"Aucun émulateur ne répond sur {host}:{port}. Lancez-le avec : rusty-cpc --gdb {port}";
        if (host == "127.0.0.1" && !IsPortOpenHere(port))
            throw new GdbException(absent);
        var tcp = new TcpClient { NoDelay = true };
        GdbClient? client = null;
        try
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timer.CancelAfter(limit);
            try
            {
                await tcp.ConnectAsync(host, port, timer.Token);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancel.IsCancellationRequested)
            {
                throw new GdbException(absent, ex);
            }
            client = new GdbClient(tcp, limit);
            await client.RequestAsync("?", cancel);
            return client;
        }
        catch
        {
            client?.Close();
            tcp.Dispose();
            throw;
        }
    }

    // Windows met 2 secondes à refuser une connexion sur un port fermé : on regarde d'abord si quelqu'un y écoute (D280)
    static bool IsPortOpenHere(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == port);
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return true;      // on ne sait pas : la connexion le dira
        }
    }

    // ---------- Registres et mémoire ----------

    public async Task<CpcRegisters> ReadRegistersAsync(CancellationToken cancel = default) =>
        CpcRegisters.Decode(FromHex(await RequestAsync("g", cancel)));

    public async Task WriteRegistersAsync(CpcRegisters registers, CancellationToken cancel = default) =>
        ExpectOk(await RequestAsync("G" + Convert.ToHexStringLower(registers.Encode()), cancel));

    public async Task<byte[]> ReadMemoryAsync(int address, int length, CancellationToken cancel = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(address);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var result = new byte[length];
        for (int at = 0; at < length; at += Chunk)
        {
            int size = Math.Min(Chunk, length - at);
            byte[] bytes = FromHex(await RequestAsync($"m{address + at:x},{size:x}", cancel));
            if (bytes.Length != size)
                throw new GdbException($"Lecture en &{address + at:X4} : {size} octets demandés, {bytes.Length} reçus.");
            bytes.CopyTo(result, at);
        }
        return result;
    }

    public async Task WriteMemoryAsync(int address, ReadOnlyMemory<byte> bytes, CancellationToken cancel = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(address);
        for (int at = 0; at < bytes.Length; at += Chunk)
        {
            ReadOnlyMemory<byte> piece = bytes.Slice(at, Math.Min(Chunk, bytes.Length - at));
            ExpectOk(await RequestAsync($"M{address + at:x},{piece.Length:x}:{Convert.ToHexStringLower(piece.Span)}", cancel));
        }
    }

    /// <summary>Lit la mémoire vive, même si une ROM est branchée devant.</summary>
    public Task<byte[]> ReadRamAsync(int address, int length, CancellationToken cancel = default) =>
        ReadMemoryAsync(PhysicalRam + address, length, cancel);

    /// <summary>Écrit dans la mémoire vive, sans dépendre des banques branchées.</summary>
    public Task WriteRamAsync(int address, ReadOnlyMemory<byte> bytes, CancellationToken cancel = default) =>
        WriteMemoryAsync(PhysicalRam + address, bytes, cancel);

    // ---------- Marche, pause, points d'arrêt ----------

    public async Task AddBreakAsync(BreakKind kind, int address, int length = 1, CancellationToken cancel = default) =>
        ExpectOk(await RequestAsync($"Z{(int)kind},{address:x},{length:x}", cancel));

    public async Task RemoveBreakAsync(BreakKind kind, int address, int length = 1, CancellationToken cancel = default) =>
        ExpectOk(await RequestAsync($"z{(int)kind},{address:x},{length:x}", cancel));

    /// <summary>Exécute une instruction.</summary>
    public async Task<StopEvent> StepAsync(CancellationToken cancel = default) =>
        ParseStop(await RequestAsync("vCont;s:1", cancel));

    /// <summary>Fait repartir le CPC, sans attendre qu'il s'arrête.</summary>
    public async Task ContinueAsync(CancellationToken cancel = default)
    {
        RequireStopped();
        await SendAsync(Packet("vCont;c:1"), cancel);
        IsRunning = true;
    }

    /// <summary>Attend un point d'arrêt, sans limite de temps. L'attente peut être abandonnée : le CPC continue.</summary>
    public async Task<StopEvent> WaitForStopAsync(CancellationToken cancel = default)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Le CPC est déjà arrêté.");
        string reply = await ReceiveAsync(cancel);
        IsRunning = false;
        return ParseStop(reply);
    }

    /// <summary>Vrai si le CPC vient de s'arrêter de lui-même : WaitForStopAsync ou PauseAsync dira pourquoi. Ne le dérange pas.</summary>
    public bool HasStopped()
    {
        if (!IsRunning || early is not null)
            return early is not null;
        try
        {
            while (early is null && (bufferAt < bufferEnd || stream.DataAvailable))
            {
                if (bufferAt == bufferEnd)
                    (bufferAt, bufferEnd) = (0, stream.Read(buffer));
                while (early is null && bufferAt < bufferEnd)
                    early = Accept((char)buffer[bufferAt++]);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw Lost(ex);
        }
        return early is not null;
    }

    /// <summary>Annonce ce que fait le client (rusty-cpc le montre). Un autre émulateur peut l'ignorer.</summary>
    public async Task ShowActivityAsync(ClientActivity activity, CancellationToken cancel = default)
    {
        try
        {
            await MonitorAsync(activity switch
            {
                ClientActivity.Watching => "debug off",
                ClientActivity.Ended => "debug end",
                _ => "debug on"
            }, cancel);
        }
        catch (GdbException) when (IsConnected) { }   // commande inconnue
    }

    /// <summary>Met le CPC en pause. Rend l'arrêt constaté : un point d'arrêt a pu être atteint juste avant.</summary>
    public async Task<StopEvent> PauseAsync(CancellationToken cancel = default)
    {
        if (!IsRunning)
            return new StopEvent(StopReason.Stopped);
        string reply = await LimitedAsync(async limit =>
        {
            await SendAsync([0x03], limit);
            return await ReceiveAsync(limit);
        }, cancel);
        IsRunning = false;
        return ParseStop(reply);
    }

    /// <summary>
    /// Fait un travail pendant que le CPC est arrêté, puis le fait repartir s'il tournait, même après une erreur.
    /// Si un point d'arrêt vient d'être atteint, le CPC reste arrêté et stopped est appelé.
    /// </summary>
    public async Task<T> WithPausedAsync<T>(Func<Task<T>> work, Action<StopEvent>? stopped = null, CancellationToken cancel = default)
    {
        bool resume = false;
        if (IsRunning)
        {
            StopEvent stop = await PauseAsync(cancel);
            resume = stop.Reason == StopReason.Paused;
            if (!resume)
                stopped?.Invoke(stop);
        }
        try
        {
            return await work();
        }
        finally
        {
            if (resume && IsConnected && !IsRunning)
                await ContinueAsync(CancellationToken.None);
        }
    }

    /// <summary>Commande propre à l'émulateur (« monitor » dans GDB) : reset, state. Rend son texte.</summary>
    public async Task<string> MonitorAsync(string command, CancellationToken cancel = default)
    {
        RequireStopped();
        return await LimitedAsync(async limit =>
        {
            await SendAsync(Packet("qRcmd," + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(command))), limit);
            var text = new StringBuilder();
            while (true)
            {
                string reply = await ReceiveAsync(limit);
                if (reply == "OK")
                    return text.ToString();
                if (reply.Length > 1 && reply[0] == 'O')
                    text.Append(Encoding.UTF8.GetString(FromHex(reply[1..])));
                else if (reply.Length == 0)
                    throw new GdbException($"Commande inconnue de l'émulateur : {command}.");
                else
                {
                    ThrowIfError(reply);
                    return text.Append(Encoding.UTF8.GetString(FromHex(reply))).ToString();
                }
            }
        }, cancel);
    }

    /// <summary>Se déconnecte : les points d'arrêt sont effacés et le CPC repart.</summary>
    public async ValueTask DisposeAsync()
    {
        if (IsConnected)
        {
            try
            {
                if (IsRunning)
                    await PauseAsync();
                await RequestAsync("D", CancellationToken.None);
            }
            catch (GdbException) { }   // déjà coupé : l'émulateur fait la même chose tout seul
        }
        Close();
    }

    void Close()
    {
        IsConnected = false;
        IsRunning = false;
        tcp.Dispose();
    }

    // ---------- Messages : $texte#somme, accusés de réception par « + » ----------

    void RequireStopped()
    {
        if (IsRunning)
            throw new InvalidOperationException("Le CPC tourne : mettez-le d'abord en pause (PauseAsync, WithPausedAsync).");
    }

    async Task<string> RequestAsync(string text, CancellationToken cancel)
    {
        RequireStopped();
        string reply = await LimitedAsync(async limit =>
        {
            await SendAsync(Packet(text), limit);
            return await ReceiveAsync(limit);
        }, cancel);
        ThrowIfError(reply);
        return reply;
    }

    // Après une demande abandonnée, on ne saurait plus à quelle question correspond la réponse suivante : on coupe.
    async Task<T> LimitedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancel)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timer.CancelAfter(timeout);
        try
        {
            return await work(timer.Token);
        }
        catch (OperationCanceledException)
        {
            Close();
            if (cancel.IsCancellationRequested)
                throw;
            throw new GdbException($"L'émulateur n'a pas répondu en {timeout.TotalSeconds:0.#} s. Connexion fermée.");
        }
    }

    static byte[] Packet(string text)
    {
        int sum = 0;
        foreach (char c in text)
            sum += c;
        return Encoding.Latin1.GetBytes($"${text}#{sum & 0xFF:x2}");
    }

    async Task SendAsync(byte[] bytes, CancellationToken cancel)
    {
        if (!IsConnected)
            throw new GdbException("La connexion avec l'émulateur est fermée.");
        try
        {
            await stream.WriteAsync(bytes, cancel);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw Lost(ex);
        }
    }

    async Task<string> ReceiveAsync(CancellationToken cancel)
    {
        while (true)
        {
            if (early is string received)
            {
                early = null;
                await SendAsync([(byte)'+'], CancellationToken.None);
                return received;
            }
            while (bufferAt < bufferEnd)
                if (Accept((char)buffer[bufferAt++]) is string message)
                {
                    await SendAsync([(byte)'+'], CancellationToken.None);
                    return message;
                }

            if (!IsConnected)
                throw new GdbException("La connexion avec l'émulateur est fermée.");
            try
            {
                int count = await stream.ReadAsync(buffer, cancel);
                (bufferAt, bufferEnd) = (0, count);
                if (count == 0)
                    throw Lost(null);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw Lost(ex);
            }
        }
    }

    // Un caractère reçu ; rend le message quand il est complet
    string? Accept(char c)
    {
        switch (part)
        {
            case Part.Outside:
                if (c == '$')
                {
                    body.Clear();
                    part = Part.Body;
                }
                else if (c == '-')
                    throw Broken("L'émulateur a reçu un message abîmé.");
                return null;
            case Part.Body:
                if (c == '#')
                    part = Part.FirstDigit;
                else
                    body.Append(c);
                return null;
            case Part.FirstDigit:
                firstDigit = c;
                part = Part.SecondDigit;
                return null;
            default:
                part = Part.Outside;
                int sum = 0;
                foreach (char b in body.ToString())
                    sum += b;
                if (!int.TryParse($"{firstDigit}{c}", NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int wanted)
                    || wanted != (sum & 0xFF))
                    throw Broken("Message abîmé (somme de contrôle fausse).");
                return Expand(body.ToString());
        }
    }

    // Répétitions : « X*n » veut dire X, puis encore (code de n - 29) fois X
    string Expand(string text)
    {
        if (!text.Contains('*'))
            return text;
        var result = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '*')
            {
                result.Append(text[i]);
                continue;
            }
            if (result.Length == 0 || i + 1 >= text.Length || text[i + 1] < 32)
                throw Broken("Message abîmé (répétition incomplète).");
            result.Append(result[^1], text[++i] - 29);
        }
        return result.ToString();
    }

    GdbException Broken(string message)
    {
        Close();
        return new GdbException(message + " Connexion fermée.");
    }

    GdbException Lost(Exception? inner)
    {
        Close();
        return new GdbException("L'émulateur a fermé la connexion (un seul client à la fois).", inner);
    }

    static void ThrowIfError(string reply)
    {
        if (reply.Length == 3 && reply[0] == 'E' && char.IsAsciiHexDigit(reply[1]) && char.IsAsciiHexDigit(reply[2]))
            throw new GdbException($"L'émulateur a refusé la demande (erreur {reply[1..]}), par exemple une adresse hors de la mémoire.");
    }

    static void ExpectOk(string reply)
    {
        if (reply != "OK")
            throw new GdbException(reply.Length == 0 ? "L'émulateur ne connaît pas cette demande." : $"Réponse inattendue : {reply}");
    }

    static byte[] FromHex(string text)
    {
        try { return Convert.FromHexString(text); }
        catch (FormatException ex) { throw new GdbException($"Réponse inattendue : {text}", ex); }
    }

    // S05, T05thread:01;, T05thread:01;swbreak:;, T05...watch:4a48;, S02 (pause)
    static StopEvent ParseStop(string reply)
    {
        if (reply.Length < 3 || reply[0] is not ('S' or 'T'))
            throw new GdbException($"Réponse inattendue : {reply}");
        if (reply[0] == 'T')
            foreach (string field in reply[3..].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] pair = field.Split(':', 2);
                StopReason? reason = pair[0] switch
                {
                    "swbreak" or "hwbreak" => StopReason.Breakpoint,
                    "watch" => StopReason.Write,
                    "rwatch" => StopReason.Read,
                    "awatch" => StopReason.Access,
                    _ => null
                };
                if (reason is null)
                    continue;
                int? address = pair.Length == 2
                    && int.TryParse(pair[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int a) ? a : null;
                return new StopEvent(reason.Value, address);
            }
        return new StopEvent(reply.Substring(1, 2) == "02" ? StopReason.Paused : StopReason.Stopped);
    }
}
