// Copyright (C) 2026 RetroPoke
// Ce programme est un logiciel libre : vous pouvez le redistribuer et/ou le modifier
// selon les termes de la licence publique générale GNU, version 3.
// Il est distribué sans aucune garantie. Voir le fichier LICENSE.

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace CpcIde;

/// <summary>
/// Points d'arrêt du programme ouvert (D280). Ils suivent leur ligne quand le texte change ; un autre fichier n'en a pas.
/// </summary>
sealed class Breakpoints
{
    readonly List<TextAnchor> anchors = [];
    TextDocument? document;
    (IReadOnlyList<int> Lines, int Count)? replacing;      // tout le texte est en train d'être remplacé (RENUM, LIST)

    public event Action? Changed;

    /// <summary>Rangées de l'éditeur (à partir de 1), dans l'ordre.</summary>
    public IReadOnlyList<int> Lines => anchors.Where(a => !a.IsDeleted).Select(a => a.Line).Distinct().Order().ToList();

    public void Attach(TextDocument? next)
    {
        if (document is not null)
        {
            document.Changing -= OnChanging;
            document.Changed -= OnChanged;
        }
        anchors.Clear();
        document = next;
        if (document is not null)
        {
            document.Changing += OnChanging;
            document.Changed += OnChanged;
        }
        Changed?.Invoke();
    }

    /// <summary>Rend vrai si la ligne a maintenant un point d'arrêt.</summary>
    public bool Toggle(int line)
    {
        bool had = anchors.RemoveAll(a => a.IsDeleted || a.Line == line) > 0 && !Lines.Contains(line);
        if (!had)
            Add(line);
        Changed?.Invoke();
        return !had;
    }

    public void Clear()
    {
        anchors.Clear();
        Changed?.Invoke();
    }

    void Add(int line)
    {
        TextAnchor anchor = document!.CreateAnchor(document.GetLineByNumber(line).Offset);
        anchor.MovementType = AnchorMovementType.AfterInsertion;      // Entrée au début de la ligne : elle descend, lui aussi
        anchors.Add(anchor);
    }

    void OnChanging(object? sender, DocumentChangeEventArgs e) =>
        replacing = e.RemovalLength > 0 && e.RemovalLength == document!.TextLength ? (Lines, document.LineCount) : null;

    void OnChanged(object? sender, DocumentChangeEventArgs e)
    {
        if (replacing is (IReadOnlyList<int> lines, int count))
        {
            replacing = null;
            anchors.Clear();
            if (document!.LineCount == count)
                foreach (int line in lines)
                    Add(line);
        }
        if (anchors.Count > 0)
            Changed?.Invoke();
    }
}

/// <summary>
/// Marge à gauche des numéros (D280) : un disque rouge par point d'arrêt (clic : poser ou enlever), une flèche sur la ligne où le
/// CPC est arrêté. Dessine aussi le cadre de cette ligne dans le texte.
/// </summary>
sealed class BreakpointMargin : AbstractMargin, IBackgroundRenderer
{
    readonly Breakpoints breakpoints;
    readonly Action<int> toggle;
    int? currentLine;
    bool high;

    public BreakpointMargin(Breakpoints breakpoints, Action<int> toggle)
    {
        this.breakpoints = breakpoints;
        this.toggle = toggle;
        Cursor = new Cursor(StandardCursorType.Hand);
        breakpoints.Changed += InvalidateVisual;
    }

    /// <summary>Ligne où le CPC est arrêté, ou null.</summary>
    public int? CurrentLine
    {
        get => currentLine;
        set
        {
            if (currentLine == value)
                return;
            currentLine = value;
            Redraw();
        }
    }

    public bool HighContrast
    {
        get => high;
        set
        {
            high = value;
            Redraw();
        }
    }

    public KnownLayer Layer => KnownLayer.Background;

    void Redraw()
    {
        InvalidateMeasure();
        InvalidateVisual();
        TextView?.InvalidateLayer(KnownLayer.Background);
    }

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
    }

    void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(18, TextView?.DefaultLineHeight ?? 18), 0);

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));      // pour recevoir les clics partout
        if (TextView is not { VisualLinesValid: true } view)
            return;
        IReadOnlyList<int> lines = breakpoints.Lines;
        double width = Bounds.Width;
        foreach (VisualLine line in view.VisualLines)
        {
            int number = line.FirstDocumentLine.LineNumber;
            bool stop = lines.Contains(number), here = number == currentLine;
            if (!stop && !here)
                continue;
            double middle = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.LineMiddle) - view.ScrollOffset.Y;
            var center = new Point(width / 2, middle);
            double radius = width * 0.36;
            if (stop)
                context.DrawEllipse(Brush.Parse(high ? "#FF0000" : "#E02020"), new Pen(Brushes.White, high ? 2 : 1), center, radius, radius);
            if (here)
            {
                double r = stop ? radius * 0.62 : radius;
                var arrow = new StreamGeometry();
                using (StreamGeometryContext shape = arrow.Open())
                {
                    shape.BeginFigure(center + new Point(-r * 0.7, -r), true);
                    shape.LineTo(center + new Point(r, 0));
                    shape.LineTo(center + new Point(-r * 0.7, r));
                    shape.EndFigure(true);
                }
                context.DrawGeometry(high ? Brushes.White : Brush.Parse("#FFD000"), null, arrow);
            }
        }
    }

    // Ligne où le CPC est arrêté : fond plus clair et cadre
    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (currentLine is not int number || !textView.VisualLinesValid
            || textView.VisualLines.FirstOrDefault(l => l.FirstDocumentLine.LineNumber == number) is not VisualLine line)
            return;
        var area = new Rect(1, line.VisualTop - textView.ScrollOffset.Y, Math.Max(0, textView.Bounds.Width - 2), line.Height);
        drawingContext.DrawRectangle(Brush.Parse(high ? "#000000" : "#3030C0"),
                                     new Pen(high ? Brushes.White : Brush.Parse("#FFD000"), 2), area);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (TextView is not { } view || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        view.EnsureVisualLines();
        if (view.GetVisualLineFromVisualTop(e.GetPosition(view).Y + view.ScrollOffset.Y) is VisualLine line)
        {
            e.Handled = true;
            toggle(line.FirstDocumentLine.LineNumber);
        }
    }
}
