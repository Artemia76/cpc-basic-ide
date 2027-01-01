// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using CpcBasic.Core;
using CpcBasic.Core.Codegen;

namespace CpcBasic.Remote;

/// <summary>Où en est le suivi des variables.</summary>
public enum LiveState
{
    /// <summary>Le programme de l'éditeur n'est pas compilé.</summary>
    NoProgram,
    /// <summary>Aucun émulateur ne répond ; l'appel suivant réessaie.</summary>
    NoEmulator,
    /// <summary>Le CPC ne contient pas ce programme.</summary>
    NotLoaded,
    Running,
    Paused
}

/// <param name="Values">Une par variable ou tableau, dans l'ordre de BasicVariables.Symbols ; vide si les valeurs
/// n'ont pas de sens (états NoProgram, NoEmulator, NotLoaded).</param>
/// <param name="Error">Ce qu'a répondu l'émulateur (état NoEmulator).</param>
public sealed record LiveSnapshot(LiveState State, IReadOnlyList<LiveValue> Values, string? Error = null);

/// <param name="Text">« 500 », « "BONJOUR" », « (2, 3) 0, 1, 2, ... » pour un tableau.</param>
public sealed record LiveValue(ProgramSymbol Symbol, string Text);

/// <summary>
/// Suivi des variables d'un programme pendant qu'il tourne dans un émulateur (D279) : le moteur du panneau de l'éditeur.
/// RefreshAsync est appelé régulièrement ; il se connecte au besoin, et se reconnecte si l'émulateur a été relancé.
/// Les appels peuvent se croiser (un clic pendant une lecture) : ils passent l'un après l'autre.
/// </summary>
public sealed class LiveVariables(string host = "127.0.0.1", int port = GdbClient.DefaultPort, TimeSpan? timeout = null) : IAsyncDisposable
{
    /// <summary>Cases montrées pour un tableau.</summary>
    const int CellsShown = 12;

    readonly SemaphoreSlim oneAtATime = new(1);
    CompileResult? compiled;
    CpcLanguage language;
    GdbClient? client;
    bool disposed;

    /// <summary>Le programme à suivre, ou null s'il n'est pas compilé.</summary>
    public void SetProgram(CompileResult? program, CpcLanguage language = CpcLanguage.French)
    {
        compiled = program?.Program is null ? null : program;
        this.language = language;
    }

    /// <summary>Lit toutes les variables. Ne lève pas d'erreur si l'émulateur manque : l'état le dit.</summary>
    public async Task<LiveSnapshot> RefreshAsync()
    {
        await oneAtATime.WaitAsync();
        try
        {
            if (disposed || compiled is not CompileResult program)
                return new LiveSnapshot(LiveState.NoProgram, []);
            try
            {
                GdbClient connected = await ConnectAsync();
                var variables = new BasicVariables(connected, program, language);
                List<LiveValue>? values = await connected.WithPausedAsync(async () =>
                    await variables.IsLoadedAsync() ? await ReadAllAsync(variables) : null);
                return values is null ? new LiveSnapshot(LiveState.NotLoaded, [])
                    : new LiveSnapshot(connected.IsRunning ? LiveState.Running : LiveState.Paused, values);
            }
            catch (GdbException ex)
            {
                await DisconnectAsync();
                return new LiveSnapshot(LiveState.NoEmulator, [], ex.Message);
            }
        }
        finally
        {
            oneAtATime.Release();
        }
    }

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

    /// <summary>Arrête le CPC, ou le fait repartir. Rend vrai s'il tourne.</summary>
    public async Task<bool> TogglePauseAsync()
    {
        await oneAtATime.WaitAsync();
        try
        {
            GdbClient connected = await ConnectAsync();
            if (connected.IsRunning)
                await connected.PauseAsync();
            else
                await connected.ContinueAsync();
            return connected.IsRunning;
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    /// <summary>Se déconnecte : le CPC repart s'il était en pause.</summary>
    public async ValueTask DisposeAsync()
    {
        await oneAtATime.WaitAsync();
        try
        {
            disposed = true;
            await DisconnectAsync();
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    async Task<T> WithVariablesAsync<T>(Func<BasicVariables, Task<T>> work)
    {
        await oneAtATime.WaitAsync();
        try
        {
            if (compiled is not CompileResult program)
                throw new ArgumentException("Le programme n'est pas compilé.");
            GdbClient connected = await ConnectAsync();
            return await connected.WithPausedAsync(() => work(new BasicVariables(connected, program, language)));
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    // La connexion met le CPC en pause : on le fait repartir aussitôt
    async Task<GdbClient> ConnectAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (client is { IsConnected: true })
            return client;
        await DisconnectAsync();
        client = await GdbClient.ConnectAsync(host, port, timeout);
        await client.ContinueAsync();
        return client;
    }

    async Task DisconnectAsync()
    {
        GdbClient? old = client;
        client = null;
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
