// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AvaloniaEdit;
using CpcBasic.Core;
using CpcBasic.Core.Editing;
using CpcBasic.Remote;

namespace CpcIde;

// Menu Débogage (D280) : lancer le programme dans rusty-cpc, avec ou sans points d'arrêt, et l'exécuter ligne par ligne.
// Le dialogue avec l'émulateur est dans LiveProgram, montré par le panneau « Variables en direct » : chaque commande l'ouvre.
public partial class MainWindow
{
    readonly Breakpoints breakpoints = new();
    BreakpointMargin breakpointMargin = null!;
    string? followedText;      // texte du programme suivi par le panneau ; différent : ses numéros de ligne ne sont plus bons

    void InitializeDebugging()
    {
        breakpointMargin = new BreakpointMargin(breakpoints, ToggleBreakpoint);
        Editor.TextArea.LeftMargins.Insert(0, breakpointMargin);
        Editor.TextArea.TextView.BackgroundRenderers.Add(breakpointMargin);
        Editor.DocumentChanged += (_, _) => breakpoints.Attach(Editor.Document);
        breakpoints.Attach(Editor.Document);
        breakpoints.Changed += UpdateStatus;
        // Le texte n'est plus celui du programme arrêté : la flèche montrerait une autre ligne
        Editor.TextChanged += (_, _) =>
        {
            if (breakpointMargin.CurrentLine is not null && Editor.Text != followedText)
                ShowCurrentLine(null);
        };
    }

    async void OnInjectClick(object? sender, RoutedEventArgs e) => await InjectInEmulatorAsync();
    async void OnRunClick(object? sender, RoutedEventArgs e) => await RunInEmulatorAsync(debug: false);
    async void OnRunDebugClick(object? sender, RoutedEventArgs e) => await RunInEmulatorAsync(debug: true);
    async void OnPauseClick(object? sender, RoutedEventArgs e) => await (await OpenLiveAsync()).TogglePauseAsync();
    async void OnStepClick(object? sender, RoutedEventArgs e) => await (await OpenLiveAsync()).StepAsync();
    async void OnStopClick(object? sender, RoutedEventArgs e) => await (await OpenLiveAsync()).StopProgramAsync();
    void OnBreakpointClick(object? sender, RoutedEventArgs e) => ToggleBreakpoint(Editor.TextArea.Caret.Line);
    void OnBreakpointListClick(object? sender, RoutedEventArgs e) => ListBreakpoints();
    void OnClearBreakpointsClick(object? sender, RoutedEventArgs e) => ClearBreakpoints();
    async void OnChooseEmulatorClick(object? sender, RoutedEventArgs e) => await ChooseEmulatorAsync();

    /// <summary>Les raccourcis du menu Débogage. Rend vrai si la touche en est un.</summary>
    async Task<bool> DebugKeyAsync(KeyEventArgs e)
    {
        Func<Task>? action = (e.Key, e.KeyModifiers) switch
        {
            (Key.R, KeyModifiers.Control) => () => RunInEmulatorAsync(debug: false),
            (Key.R, KeyModifiers.Control | KeyModifiers.Shift) => () => RunInEmulatorAsync(debug: true),
            (Key.F10, KeyModifiers.None) => async () => await (await OpenLiveAsync()).StepAsync(),
            (Key.F10, KeyModifiers.Control) => async () => await (await OpenLiveAsync()).TogglePauseAsync(),
            (Key.F10, KeyModifiers.Control | KeyModifiers.Shift) => async () => await (await OpenLiveAsync()).StopProgramAsync(),
            (Key.B, KeyModifiers.Control) => () => { ToggleBreakpoint(Editor.TextArea.Caret.Line); return Task.CompletedTask; },
            (Key.B, KeyModifiers.Control | KeyModifiers.Shift) => () => { ListBreakpoints(); return Task.CompletedTask; },
            _ => null
        };
        if (action is null)
            return false;
        e.Handled = true;
        await action();
        return true;
    }

    // ---------- Lancer ----------

    async Task RunInEmulatorAsync(bool debug)
    {
        if (await PrepareAsync() is LivePanel panel)
            await panel.RunAsync(debug, breakpoints.Lines);
    }

    async Task InjectInEmulatorAsync()
    {
        if (await PrepareAsync() is LivePanel panel)
            await panel.InjectAsync();
    }

    // Programme compilé, panneau ouvert, émulateur joignable ; sinon null, et la raison est affichée
    async Task<LivePanel?> PrepareAsync()
    {
        CompileResult? program = CompileForLive();
        if (program is null)
        {
            Verify();      // montre les erreurs
            return null;
        }
        LivePanel panel = await OpenLiveAsync();
        panel.Follow(program);
        return await panel.IsEmulatorThereAsync() || await StartEmulatorAsync(panel) ? panel : null;
    }

    async Task<bool> StartEmulatorAsync(LivePanel panel)
    {
        if (!File.Exists(settings.EmulatorPath) && !await ChooseEmulatorAsync())
        {
            ShowError($"Aucun émulateur ne répond. Lancez « rusty-cpc --gdb {settings.EmulatorPort} », ou indiquez où est rusty-cpc (menu Débogage, Choisir l'émulateur).");
            return false;
        }
        string path = settings.EmulatorPath!;
        try
        {
            var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = EmulatorFolder(path) };
            start.ArgumentList.Add("--gdb");
            start.ArgumentList.Add(settings.EmulatorPort.ToString());
            ShowMessage($"Lancement de l'émulateur : {path}");
            using Process process = Process.Start(start)!;
            for (int i = 0; i < 100; i++)
            {
                if (await panel.IsEmulatorThereAsync())
                    return true;
                if (process.HasExited)
                    break;
                await Task.Delay(100);
            }
            ShowError($"L'émulateur lancé ne répond pas : {path} --gdb {settings.EmulatorPort}. Il faut une version de rusty-cpc qui a l'option --gdb, et un port libre.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            ShowError($"Impossible de lancer l'émulateur {path} : {ex.Message}");
        }
        return false;
    }

    // rusty-cpc compilé dans son dépôt (target/debug) cherche ses ROM dans « media », sous le dossier courant
    static string EmulatorFolder(string path)
    {
        string own = Path.GetDirectoryName(Path.GetFullPath(path))!;
        for (DirectoryInfo? folder = new(own); folder is not null; folder = folder.Parent)
            if (Directory.Exists(Path.Combine(folder.FullName, "media", "roms")))
                return folder.FullName;
        return own;
    }

    async Task<bool> ChooseEmulatorAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Où est l'émulateur rusty-cpc ?",
            AllowMultiple = false,
            FileTypeFilter = OperatingSystem.IsWindows() ? [new("Émulateur rusty-cpc") { Patterns = ["*.exe"] }] : [FilePickerFileTypes.All]
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not string path)
            return false;
        settings.EmulatorPath = path;
        settings.Save();
        ShowMessage($"Émulateur : {path}. Exécuter (Ctrl+R) le lance s'il n'est pas déjà ouvert.");
        return true;
    }

    // ---------- Points d'arrêt ----------

    async void ToggleBreakpoint(int line)
    {
        bool added = breakpoints.Toggle(line);
        ShowMessage($"Point d'arrêt {(added ? "posé" : "enlevé")} : {Describe(line)}. {await SendBreakpointsAsync()}");
    }

    async void ClearBreakpoints()
    {
        int count = breakpoints.Lines.Count;
        breakpoints.Clear();
        await SendBreakpointsAsync();
        ShowMessage(count == 0 ? "Il n'y a pas de point d'arrêt." : $"{count} point(s) d'arrêt effacé(s).");
    }

    void ListBreakpoints()
    {
        IReadOnlyList<int> lines = breakpoints.Lines;
        var items = new List<MessageItem>
        {
            new(lines.Count == 0 ? "Aucun point d'arrêt. Ctrl+B en pose un sur la ligne du curseur (ou un clic à gauche des numéros)."
                                 : $"{lines.Count} point(s) d'arrêt (F6, puis les flèches et Entrée pour aller à la ligne) :", 0)
        };
        items.AddRange(lines.Select(line => new MessageItem($"Rangée {line} : {RowText(line).Trim()}", line)));
        ShowMessages(items);
    }

    // Pendant un débogage, les points changent tout de suite, si le texte est encore celui du programme lancé
    async Task<string> SendBreakpointsAsync()
    {
        if (livePanel is not { IsDebugging: true } panel)
            return "Exécuter avec débogage : Ctrl+Maj+R.";
        if (Editor.Text != followedText)
            return "Le programme a changé : il agira au prochain lancement (Ctrl+Maj+R).";
        await panel.SetBreakLinesAsync(breakpoints.Lines);
        return "";
    }

    // ---------- Où en est le programme ----------

    void OnLiveChanged(LiveSnapshot snapshot)
    {
        PauseMenu.Header = snapshot.State is LiveState.Paused or LiveState.Ended ? "_Continuer" : "_Pause";
        ShowCurrentLine(snapshot.State == LiveState.Paused && Editor.Text == followedText ? snapshot.Line : null);
    }

    // Le curseur va sur la ligne où le CPC vient de s'arrêter : on la voit, et un lecteur d'écran la lit
    void ShowCurrentLine(int? line)
    {
        if (line > Editor.Document.LineCount)
            line = null;
        if (line == breakpointMargin.CurrentLine)
            return;
        breakpointMargin.CurrentLine = line;
        if (line is int number)
        {
            Editor.TextArea.Caret.Position = new TextViewPosition(number, 1);
            Editor.ScrollToLine(number);
        }
        UpdateStatus();
    }

    string RowText(int line) => Editor.Document.GetText(Editor.Document.GetLineByNumber(line));

    // « ligne 50 (rangée 5) », ou « rangée 5 » sans numéro BASIC
    string Describe(int line) =>
        line <= Editor.Document.LineCount && DirectCommands.LeadingNumber(RowText(line), out _) is int basic
            ? $"ligne {basic} (rangée {line})" : $"rangée {line}";
}
