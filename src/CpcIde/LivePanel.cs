// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CpcBasic.Core;
using CpcBasic.Core.Codegen;
using CpcBasic.Core.Language;
using CpcBasic.Remote;

namespace CpcIde;

/// <summary>
/// Panneau « Variables en direct » (Ctrl+F4, D279) : les valeurs du programme pendant qu'il tourne dans rusty-cpc, relues
/// deux fois par seconde. Un ● marque ce qui vient de changer. Entrée sur une variable, ou un double clic : la changer, comme
/// en BASIC (SCORE%=500). Échap : retour à l'éditeur. Tout le dialogue avec l'émulateur est dans LiveVariables.
/// </summary>
public sealed class LivePanel : UserControl
{
    static readonly TimeSpan Period = TimeSpan.FromMilliseconds(500);

    // Une ligne de la liste, mise à jour sur place : la ligne choisie et le défilement ne bougent pas
    sealed class Row(ProgramSymbol symbol) : INotifyPropertyChanged
    {
        string? value;

        public event PropertyChangedEventHandler? PropertyChanged;
        public ProgramSymbol Symbol { get; } = symbol;
        public bool Changed { get; private set; }
        public string Mark => Changed ? "●" : "";
        public string Text => $"{Symbol.Shown} = {value}";

        public void Show(string next)
        {
            bool changed = value is not null && value != next;
            if (changed == Changed && value == next)
                return;
            (value, Changed) = (next, changed);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Mark)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
        }

        public void Forget() => value = null;

        // Ce que lit un lecteur d'écran
        public override string ToString() => Text;
    }

    readonly LiveVariables live;
    readonly Func<CompileResult?> compile;
    readonly Func<CpcLanguage> language;
    readonly Action leave;
    readonly DispatcherTimer timer = new() { Interval = Period };
    readonly TextBlock title = new() { Text = "Variables en direct", FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
    readonly ListBox list = new();
    readonly TextBox input = new() { PlaceholderText = "SCORE%=500" };
    readonly TextBlock answer = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button pause = new() { Content = "Pause", IsEnabled = false };
    readonly Button inject = new() { Content = "Placer dans le CPC" };
    readonly DockPanel root = new() { Margin = new Thickness(10) };

    List<Row> rows = [];
    int port;
    bool refreshing, hasProgram;

    /// <param name="compile">Compile le texte de l'éditeur avec ses réglages ; null s'il a des erreurs.</param>
    /// <param name="language">Version du CPC, pour montrer les lettres accentuées des textes.</param>
    /// <param name="leave">Rend le clavier à l'éditeur.</param>
    public LivePanel(int port, Func<CompileResult?> compile, Func<CpcLanguage> language, Action leave)
    {
        this.port = port;
        this.compile = compile;
        this.language = language;
        this.leave = leave;
        live = new LiveVariables(port: port);

        AutomationProperties.SetName(list, "Variables en direct");
        AutomationProperties.SetName(input, "Changer une variable, par exemple SCORE%=500");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(answer, AutomationLiveSetting.Polite);
        ToolTip.SetTip(inject, "Compile le programme et le place dans la mémoire du CPC, sans disquette. Le CPC doit être à l'invite Ready.");
        ToolTip.SetTip(pause, "Arrête le CPC, ou le fait repartir");

        list.ItemTemplate = new FuncDataTemplate<Row>((_, _) =>
        {
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Cascadia Code,Consolas,Menlo,Monospace") };
            text.Bind(TextBlock.TextProperty, new Binding(nameof(Row.Text)));
            var mark = new TextBlock();
            mark.Bind(TextBlock.TextProperty, new Binding(nameof(Row.Mark)));
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*") };
            Grid.SetColumn(text, 1);
            line.Children.Add(mark);
            line.Children.Add(text);
            return line;
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(pause);
        buttons.Children.Add(inject);
        var bottom = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
        bottom.Children.Add(input);
        bottom.Children.Add(answer);
        bottom.Children.Add(buttons);
        foreach ((Control part, Dock dock) in new (Control, Dock)[] { (title, Dock.Top), (status, Dock.Top), (bottom, Dock.Bottom) })
        {
            DockPanel.SetDock(part, dock);
            root.Children.Add(part);
        }
        root.Children.Add(list);
        Content = root;

        timer.Tick += async (_, _) => await RefreshAsync();
        pause.Click += async (_, _) => await TryAsync(async () => { await live.TogglePauseAsync(); return ""; });
        inject.Click += async (_, _) => await InjectAsync();
        list.DoubleTapped += (_, _) => EditSelected();
        // « Tunnel » : avant la liste, qui garde Entrée pour elle
        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                EditSelected();
            }
        }, RoutingStrategies.Tunnel);
        input.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(input.Text))
                return;
            e.Handled = true;
            string wanted = input.Text;
            await TryAsync(async () => "✓ " + await live.AssignAsync(wanted));
        };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            leave();
        };
    }

    /// <summary>Commence à suivre le programme de l'éditeur.</summary>
    public async Task StartAsync()
    {
        Recompile();
        timer.Start();
        await RefreshAsync();
    }

    /// <summary>S'arrête et se déconnecte : le CPC repart s'il était en pause. Le panneau ne sert plus ensuite.</summary>
    public async Task StopAsync()
    {
        timer.Stop();
        await live.DisposeAsync();
    }

    /// <summary>Un autre programme est ouvert dans l'éditeur, ou ses réglages ont changé.</summary>
    public void Recompile() => Follow(compile());

    /// <summary>Suit ce programme, qui vient d'être compilé (F5).</summary>
    public void Follow(CompileResult? program)
    {
        hasProgram = program?.Program is not null;
        live.SetProgram(program, language());
        rows = (program?.Program?.Symbols ?? []).Select(s => new Row(s)).ToList();
        list.ItemsSource = null;      // les valeurs arrivent à la lecture suivante
        answer.Text = "";
    }

    /// <summary>Le clavier va dans la liste, ou dans la case de saisie si elle est vide.</summary>
    public void FocusList()
    {
        if (list.ItemsSource is null || rows.Count == 0)
        {
            (hasProgram ? inject : (Control)input).Focus(NavigationMethod.Tab);
            return;
        }
        if (list.SelectedIndex < 0)
            list.SelectedIndex = 0;
        (list.ContainerFromIndex(list.SelectedIndex) ?? list).Focus(NavigationMethod.Tab);
    }

    public void ApplyAppearance(double fontSize, bool high)
    {
        IBrush back = Brush.Parse(high ? "#000000" : "#101010"), fore = Brush.Parse(high ? "#FFFFFF" : "#E0E0E0");
        root.Background = Background = back;
        foreach (TextBlock text in new[] { title, status, answer })
        {
            text.FontSize = fontSize;
            text.Foreground = fore;
        }
        list.FontSize = input.FontSize = pause.FontSize = inject.FontSize = fontSize;
        list.Background = back;
        list.Foreground = fore;

        // Couleurs données pour tous les états : le thème de Windows peut écrire en noir sur ce fond noir (comme D252)
        foreach (string state in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            Resources["ButtonBackground" + state] = Brush.Parse(state switch { "PointerOver" => "#505050", "Pressed" => "#707070", _ => high ? "#000000" : "#303030" });
            Resources["ButtonForeground" + state] = state == "Disabled" ? Brush.Parse("#A0A0A0") : fore;
            Resources["ButtonBorderBrush" + state] = state == "Disabled" ? Brush.Parse("#707070") : fore;
        }
        foreach (string state in new[] { "", "PointerOver", "Focused" })
        {
            Resources["TextControlBackground" + state] = back;
            Resources["TextControlForeground" + state] = fore;
            Resources["TextControlPlaceholderForeground" + state] = fore;      // le thème l'atténue déjà
            Resources["TextControlBorderBrush" + state] = fore;
        }
        input.CaretBrush = fore;
    }

    async Task RefreshAsync()
    {
        if (refreshing)        // l'émulateur met du temps à répondre : ce tour est sauté
            return;
        refreshing = true;
        try
        {
            List<Row> shown = rows;
            LiveSnapshot snapshot = await live.RefreshAsync();
            if (shown != rows)
                return;        // un autre programme est suivi depuis : réponse périmée
            Show(snapshot);
        }
        finally
        {
            refreshing = false;
        }
    }

    void Show(LiveSnapshot snapshot)
    {
        SetText(status, snapshot.State switch
        {
            LiveState.NoProgram => "Le programme a des erreurs (F5 pour les voir) : pas de variables à suivre.",
            LiveState.NoEmulator => $"En attente de l'émulateur. Lancez : rusty-cpc 6128 --gdb {port}"
                                    + (snapshot.Error?.Contains("un seul client") == true ? " (ou fermez l'autre outil qui y est connecté)." : ""),
            LiveState.NotLoaded => "Connecté, mais ce programme n'est pas dans la mémoire du CPC. Lancez-le (F5, puis RUN), ou placez-le directement. "
                                   + "Si vous l'avez modifié, recompilez-le.",
            LiveState.Paused => "CPC en pause.",
            _ => rows.Count == 0 ? "Le programme tourne. Il n'a pas de variable." : "Le programme est dans le CPC."
        });
        bool connected = snapshot.State is LiveState.NotLoaded or LiveState.Running or LiveState.Paused;
        pause.IsEnabled = connected;
        inject.IsEnabled = connected;
        if (snapshot.State is LiveState.Running or LiveState.Paused)
            pause.Content = snapshot.State == LiveState.Paused ? "Continuer" : "Pause";

        if (snapshot.Values.Count != rows.Count || rows.Count == 0)
        {
            list.ItemsSource = null;
            foreach (Row row in rows)
                row.Forget();  // au retour, tout serait marqué comme changé
            return;
        }
        for (int i = 0; i < rows.Count; i++)
            rows[i].Show(snapshot.Values[i].Text);
        list.ItemsSource ??= rows.OrderBy(r => r.Symbol.Shown, StringComparer.Ordinal).ToList();
    }

    // Un texte identique n'est pas réécrit : un lecteur d'écran le redirait deux fois par seconde
    static void SetText(TextBlock block, string text)
    {
        if (block.Text != text)
            block.Text = text;
    }

    void EditSelected()
    {
        if (list.SelectedItem is not Row row)
            return;
        if (row.Symbol.Type == VarType.String)
        {
            SetText(answer, $"{row.Symbol.Shown} est un texte : seuls les nombres peuvent être changés.");
            return;
        }
        // Tableau : la première case, à remplacer par celle voulue
        string name = row.Symbol.IsArray
            ? $"{row.Symbol.Shown[..^2]}({string.Join(",", Enumerable.Repeat("0", row.Symbol.Dimensions))})" : row.Symbol.Shown;
        input.Text = name + "=";
        input.Focus();
        input.CaretIndex = input.Text.Length;
    }

    async Task InjectAsync()
    {
        CompileResult? program = compile();
        Follow(program);
        if (program is null)
        {
            SetText(answer, "Le programme a des erreurs (F5 pour les voir).");
            return;
        }
        await TryAsync(async () => $"✓ Programme placé. Sur le CPC, tapez CALL &{await live.InjectAsync():X4}");
    }

    async Task TryAsync(Func<Task<string>> action)
    {
        try
        {
            SetText(answer, await action());
        }
        catch (Exception ex) when (ex is ArgumentException or GdbException or ObjectDisposedException)
        {
            SetText(answer, "✗ " + ex.Message);
        }
        await RefreshAsync();
    }
}
