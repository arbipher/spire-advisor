using System;
using System.Collections.Generic;
using Godot;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Ui;

/// <summary>Click targets outside the native choices, plus a persistent per-branch progress panel.</summary>
internal sealed class SimulationOverlay : IDisposable
{
    internal readonly record struct Anchor(Control Target, int Index, bool Running);
    internal readonly record struct Row(string Choice, string State, string Detail, bool Running);

    private readonly CanvasLayer _layer;
    private readonly Viewport _viewport;
    private readonly PanelContainer _panel;
    private readonly Button _title;
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _rows;
    private readonly Action<long, int> _start;
    private readonly List<Anchor> _anchors = new();
    private readonly List<(Anchor Anchor, Rect2 Rect)> _bounds = new();
    private readonly List<Rect2> _occupied = new();
    private readonly List<ChoiceButton> _buttons = new();
    private readonly List<Label> _rowLabels = new();
    private long _serial;
    private bool _collapsed;
    private int _rowCount;
    private float _listHeight;

    private sealed class ChoiceButton
    {
        public required Button Button;
        public long Serial;
        public int Action;
    }

    private static string T(string zh, string en) => Labels.Chinese ? zh : en;

    public SimulationOverlay(Node root, Action<long, int> start)
    {
        _start = start;
        _viewport = root.GetViewport();
        _layer = new CanvasLayer { Name = "SpireAdvisorSimulations", Layer = 91 };
        root.AddChild(_layer);
        _panel = new PanelContainer { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(.07f, .10f, .13f, .94f),
            BorderColor = Hud.ThemeAccentDim,
            BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1,
            CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6,
            ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 5, ContentMarginBottom = 5,
        };
        _panel.AddThemeStyleboxOverride("panel", style);
        _layer.AddChild(_panel);
        var box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _panel.AddChild(box);
        _title = new Button { FocusMode = Control.FocusModeEnum.None, Flat = true };
        _scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
        };
        box.AddChild(_title);
        box.AddChild(_scroll);
        _rows = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_rows);
        _title.Pressed += () =>
        {
            _collapsed = !_collapsed;
            _scroll.Visible = !_collapsed;
            _panel.ResetSize();
        };
    }

    public void SetChoices(long serial, IReadOnlyList<Anchor> anchors)
    {
        _serial = serial;
        _anchors.Clear();
        for (int i = 0; i < anchors.Count; i++) _anchors.Add(anchors[i]);
    }

    public void HideChoices()
    {
        foreach (ChoiceButton b in _buttons) b.Button.Hide();
    }

    public void SetRows(IReadOnlyList<Row> rows)
    {
        int active = 0;
        _rowCount = rows.Count;
        _listHeight = Math.Clamp(rows.Count * 24f + 5, 29, 170);
        for (int i = 0; i < rows.Count; i++)
        {
            Row row = rows[i];
            if (row.Running) active++;
            if (i == _rowLabels.Count)
            {
                var label = new Label
                {
                    MouseFilter = Control.MouseFilterEnum.Pass, ClipText = true,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                };
                label.AddThemeFontSizeOverride("font_size", 15);
                _rows.AddChild(label);
                _rowLabels.Add(label);
            }
            Label entry = _rowLabels[i];
            ApplyFont(entry, Hud.BodyFont);
            entry.Text = $"{row.Choice}  ·  {row.State}";
            entry.TooltipText = $"{entry.Text}\n{row.Detail}";
            entry.Modulate = row.Running ? Colors.White : Hud.Cream;
            entry.Show();
        }
        for (int i = rows.Count; i < _rowLabels.Count; i++) _rowLabels[i].Hide();
        ApplyFont(_title, Hud.BoldFont ?? Hud.BodyFont);
        _title.Text = T($"后台模拟 ({active}/{rows.Count})", $"Simulations ({active}/{rows.Count})");
    }

    private static void ApplyFont(Control control, Font? font)
    {
        if (font != null && control.GetThemeFont("font") != font) control.AddThemeFontOverride("font", font);
    }

    private ChoiceButton GetButton(int slot)
    {
        if (slot < _buttons.Count) return _buttons[slot];
        var button = new Button { FocusMode = Control.FocusModeEnum.None };
        button.AddThemeFontSizeOverride("font_size", 14);
        var holder = new ChoiceButton { Button = button };
        button.Pressed += () =>
        {
            if (button.Visible && !button.Disabled) _start(holder.Serial, holder.Action);
        };
        _layer.AddChild(button);
        _buttons.Add(holder);
        return holder;
    }

    public void Update(bool showPanel, bool showChoices)
    {
        Vector2 size = _viewport.GetVisibleRect().Size;
        bool layoutValid = size.X >= 120 && size.Y >= 120;
        _panel.Visible = layoutValid && showPanel && _rowCount != 0;
        if (_panel.Visible)
        {
            float width = Math.Min(350, size.X - 24);
            _scroll.CustomMinimumSize = new Vector2(width - 16, Math.Min(_listHeight, size.Y * .24f));
            _scroll.Visible = !_collapsed;
            _panel.Size = new Vector2(width, _panel.GetCombinedMinimumSize().Y);
            _panel.Position = new Vector2(size.X - _panel.Size.X - 12, Math.Min(88, size.Y * .16f));
        }

        int slot = 0;
        if (layoutValid && showChoices)
        {
            _bounds.Clear();
            _occupied.Clear();
            foreach (Anchor anchor in _anchors)
            {
                Control target = anchor.Target;
                if (!GodotObject.IsInstanceValid(target) || !target.IsVisibleInTree()) continue;
                Rect2 rect = Highlighter.ScreenRect(target);
                if (rect.Size.X < 4 || rect.Size.Y < 4 || !rect.Intersects(new Rect2(Vector2.Zero, size))) continue;
                _bounds.Add((anchor, rect));
                _occupied.Add(rect);
            }
            if (_panel.Visible) _occupied.Add(new Rect2(_panel.Position, _panel.Size));
            foreach (var (anchor, rect) in _bounds)
            {
                if (anchor.Index < 0) continue;
                ChoiceButton choice = GetButton(slot);
                Button button = choice.Button;
                ApplyFont(button, Hud.BodyFont);
                button.Text = anchor.Running ? T("模拟中", "Running") : T("模拟", "Simulate");
                button.TooltipText = T("仅在后台模拟，不会选择此项", "Run this choice offline without selecting it in the game");
                Vector2 extent = button.GetCombinedMinimumSize().Max(new Vector2(58, 26));
                if (!TryPlace(rect, extent, size, out Vector2 pos)) continue;
                choice.Serial = _serial;
                choice.Action = anchor.Index;
                button.Disabled = anchor.Running;
                button.Position = pos;
                button.Size = extent;
                button.Show();
                _occupied.Add(new Rect2(pos, extent));
                slot++;
            }
        }
        for (int i = slot; i < _buttons.Count; i++) _buttons[i].Button.Hide();
    }

    private bool TryPlace(Rect2 rect, Vector2 button, Vector2 viewport, out Vector2 position)
    {
        const float gap = 6;
        float middleX = rect.GetCenter().X - button.X / 2;
        float middleY = rect.GetCenter().Y - button.Y / 2;
        Vector2 right = new(rect.End.X + gap, middleY);
        Vector2 left = new(rect.Position.X - gap - button.X, middleY);
        Vector2 below = new(middleX, rect.End.Y + gap);
        Vector2 above = new(middleX, rect.Position.Y - gap - button.Y - 24);
        bool wide = rect.Size.X > 2.5f * rect.Size.Y;
        for (int i = 0; i < 4; i++)
        {
            Vector2 p = (wide, i) switch
            {
                (true, 0) => right, (true, 1) => left,
                (false, 0) => below, (false, 1) => right, (false, 2) => left,
                (_, 2) => below, _ => above,
            };
            if (p.X < 4 || p.Y < 4 || p.X + button.X > viewport.X - 4 || p.Y + button.Y > viewport.Y - 4)
                continue;
            Rect2 candidate = new(p, button);
            bool overlaps = false;
            foreach (Rect2 other in _occupied)
            {
                if (!other.Intersects(candidate)) continue;
                overlaps = true;
                break;
            }
            if (!overlaps)
            {
                position = p;
                return true;
            }
        }
        position = default;
        return false;
    }

    public void Dispose()
    {
        _layer.GetParent()?.RemoveChild(_layer);
        _layer.QueueFree();
    }
}
