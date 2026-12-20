using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.VRage.Core;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// The FLORA CONTROLLER box in the terminal when one Flora Controller block is selected: on/off, what
/// to clear around, and the distance slider. It sits above the game's own settings list. Reads and
/// writes go through the engine thread (Clearing.Read/Write); UI code stays on the UI thread.
/// </summary>
internal static class FloraPanel
{
    internal static FieldInfo? InspectedBlocks;

    private sealed class Ui
    {
        public StackPanel Root = null!;
        public Button Off = null!, On = null!, Whole = null!, Here = null!, Solid = null!, Soft = null!, Both = null!;
        public Border Track = null!, Fill = null!;
        public TextBlock Distance = null!, Status = null!;
        public StackPanel Details = null!;
        public object? Elements;
        public EntityId? Block;
        public ClearSettings Settings;
        public bool Dragging;
        public int Turn;                  // only the newest selection keeps refreshing
        public DateTime HoldStatusUntil;
    }

    private const double TrackWidth = 240;
    private static readonly ConditionalWeakTable<ItemsControl, Ui> _injected = new();
    private static WeakReference<ControlPanelViewModel>? _terminal;
    private static bool _loggedShown;

    public static void CtorPostfix(ControlPanelViewModel __instance) => _terminal = new(__instance);

    public static void ShowPostfix(TerminalInspectorViewModel __instance)
    {
        object? elements = __instance.PropertyElements;
        // Let the view bind first, then find it (retry once if the screen isn't built yet).
        Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() => Update(elements, retry: true)), DispatcherPriority.Background);
    }

    private static EntityId? SelectedBlock()
    {
        if (_terminal == null || !_terminal.TryGetTarget(out ControlPanelViewModel? vm)
            || InspectedBlocks?.GetValue(vm) is not List<ControlPanelEntityViewModel> { Count: 1 } blocks)
            return null;
        return blocks[0].Model.EntityId;
    }

    private static void Update(object? elements, bool retry)
    {
        ItemsControl? list = FindInspectorList(elements);
        if (list == null)
        {
            if (retry)
                DispatcherTimer.RunOnce(() => Hooks.Panel.Run(() => Update(elements, retry: false)), TimeSpan.FromMilliseconds(250));
            return;
        }
        Ui? ui = GetOrInject(list, elements);
        if (ui == null)
            return;
        ui.Elements = elements;
        ui.Dragging = false;
        ui.Block = SelectedBlock();
        ui.Root.IsVisible = false;
        if (ui.Block is { } id)
            Ask(ui, id, first: true, ++ui.Turn);
    }

    /// <summary>Reads the block on the engine thread and shows the answer, then again every second while visible.</summary>
    private static void Ask(Ui ui, EntityId id, bool first, int turn)
    {
        Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => Hooks.Main.Run(() =>
        {
            Clearing.PanelInfo info = Clearing.Read(id);
            Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() =>
            {
                if (turn != ui.Turn || ui.Block is not { } now || !now.Equals(id) || !info.IsPanel)
                    return;
                if (first)
                {
                    ui.Settings = info.Settings;
                    ui.Root.IsVisible = true;
                    Refresh(ui);
                    if (!_loggedShown)
                    {
                        _loggedShown = true;
                        Log.Write("Flora Controller settings shown in the terminal.");
                    }
                }
                if (DateTime.UtcNow >= ui.HoldStatusUntil)
                    ui.Status.Text = info.Status;
                DispatcherTimer.RunOnce(() => Hooks.Panel.Run(() =>
                {
                    if (ui.Root.IsVisible && ui.Root.IsAttachedToVisualTree() && ui.Block is { } still && still.Equals(id))
                        Ask(ui, id, first: false, turn);
                }), TimeSpan.FromSeconds(1));
            }));
        }));
    }

    private static ItemsControl? FindInspectorList(object? elements)
    {
        if (elements == null || Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
            return null;
        foreach (Visual v in window.GetVisualDescendants())
            if (v is ItemsControl ic && ReferenceEquals(ic.ItemsSource, elements))
                return ic;
        return null;
    }

    private static Ui? GetOrInject(ItemsControl list, object? elements)
    {
        if (_injected.TryGetValue(list, out Ui? existing))
            return existing;
        Ui ui = Build();
        if (list.Parent is ScrollViewer scroll)
        {
            scroll.Content = null;
            var wrapper = new StackPanel { Orientation = Orientation.Vertical };
            wrapper.Children.Add(ui.Root);
            wrapper.Children.Add(list);
            scroll.Content = wrapper;
        }
        else if (list.Parent is StackPanel { Orientation: Orientation.Vertical } stack)
            stack.Children.Insert(stack.Children.IndexOf(list), ui.Root);   // another plugin already wrapped the list
        else
        {
            Log.Write($"Settings not added: the list sits in {list.Parent?.GetType().Name ?? "nothing"}, expected ScrollViewer.");
            return null;
        }
        _injected.Add(list, ui);
        // Deselecting clears the game's list without calling Show: hide the box with it.
        if (elements is System.Collections.Specialized.INotifyCollectionChanged ncc && elements is System.Collections.ICollection coll)
            ncc.CollectionChanged += (_, _) => Hooks.Panel.Run(() => { if (coll.Count == 0) { ui.Block = null; ui.Root.IsVisible = false; } });
        return ui;
    }

    // ------------------------------------------------------------ the box

    private static Ui Build()
    {
        var ui = new Ui();
        ui.Off = MakeButton("Off", () => Change(ui, ui.Settings with { On = false }));
        ui.On = MakeButton("On", () => Change(ui, ui.Settings with { On = true }));
        ui.Solid = MakeButton("Solid", () => Change(ui, ui.Settings with { Solid = true, Soft = false }));
        ui.Soft = MakeButton("Soft", () => Change(ui, ui.Settings with { Solid = false, Soft = true }));
        ui.Both = MakeButton("Both", () => Change(ui, ui.Settings with { Solid = true, Soft = true }));
        ui.Whole = MakeButton("Whole structure", () => Change(ui, ui.Settings with { WholeStructure = true }));
        ui.Here = MakeButton("Just this block", () => Change(ui, ui.Settings with { WholeStructure = false }));

        // Own slider: two plain borders, so it does not depend on the game's control styles.
        ui.Fill = new Border { Background = new SolidColorBrush(Color.FromRgb(110, 200, 90)), HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
        ui.Track = new Border
        {
            Width = TrackWidth, Height = 18, Child = ui.Fill, CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), Cursor = new Cursor(StandardCursorType.Hand),
        };
        ui.Track.PointerPressed += (_, e) => Hooks.Panel.Run(() =>
        {
            ui.Dragging = true;
            e.Pointer.Capture(ui.Track);
            e.Handled = true;
            Drag(ui, e.GetPosition(ui.Track).X);
        });
        ui.Track.PointerMoved += (_, e) => Hooks.Panel.Run(() =>
        {
            if (ui.Dragging)
                Drag(ui, e.GetPosition(ui.Track).X);
        });
        ui.Track.PointerReleased += (_, e) => Hooks.Panel.Run(() =>
        {
            if (!ui.Dragging)
                return;
            ui.Dragging = false;
            e.Pointer.Capture(null);
            Change(ui, ui.Settings);   // only now: wiping cannot be undone, so never while sliding past a value
        });
        ui.Distance = new TextBlock { Width = 54, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Button less = MakeButton("-", () => Change(ui, ui.Settings with { Distance = Math.Max(ClearSettings.MinDistance, ui.Settings.Distance - 1) }), 30);
        Button more = MakeButton("+", () => Change(ui, ui.Settings with { Distance = Math.Min(ClearSettings.MaxDistance, ui.Settings.Distance + 1) }), 30);

        ui.Status = new TextBlock { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        ui.Details = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
        ui.Details.Children.Add(Row(Caption("Clear"), ui.Solid, ui.Soft, ui.Both));
        ui.Details.Children.Add(Note("Solid: trees and rocks. Soft: bushes and flowers."));
        ui.Details.Children.Add(Row(Caption("Around"), ui.Whole, ui.Here));
        ui.Details.Children.Add(Caption("Distance"));
        ui.Details.Children.Add(Row(less, ui.Track, more, ui.Distance));
        ui.Details.Children.Add(Note("Took too much away? Reduce the range or switch Off, save and reload."));

        var content = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
        content.Children.Add(new TextBlock { Text = "FLORA CONTROLLER", FontWeight = FontWeight.Bold, FontSize = 14 });
        content.Children.Add(Row(Caption("Clearing"), ui.Off, ui.On));
        content.Children.Add(ui.Details);
        content.Children.Add(ui.Status);

        ui.Root = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 4, 10, 12), IsVisible = false };
        ui.Root.Children.Add(new Border
        {
            Child = content,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(220, 20, 22, 26)),   // same dark plate as the Pathfinder question box
        });
        return ui;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left,
        Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 90)),
    };

    private static TextBlock Caption(string text) => new() { Text = text, Width = 80, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };

    private static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (Control c in children)
            row.Children.Add(c);
        return row;
    }

    private static Button MakeButton(string text, Action onClick, double width = 70)
    {
        var b = new Button { Content = text, Padding = new Thickness(8, 4), MinWidth = width, HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Click += (_, _) => Hooks.Panel.Run(onClick);
        return b;
    }

    private static void Drag(Ui ui, double x)
    {
        double t = Math.Clamp(x / TrackWidth, 0, 1);
        // Squared: fine steps at base distances, coarse ones at track distances.
        int metres = (int)Math.Round(ClearSettings.MinDistance + (ClearSettings.MaxDistance - ClearSettings.MinDistance) * t * t);
        ui.Settings = ui.Settings with { Distance = metres };
        Refresh(ui);
    }

    private static void Change(Ui ui, ClearSettings settings)
    {
        if (ui.Block is not { } id)
            return;
        ui.Settings = settings;
        ui.Status.Text = settings.On ? "Starting..." : "Off. Nothing is cleared.";
        ui.HoldStatusUntil = DateTime.UtcNow.AddSeconds(1.5);
        Refresh(ui);
        Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => Hooks.Main.Run(() => Clearing.Write(id, settings)));
    }

    private static void Refresh(Ui ui)
    {
        ClearSettings s = ui.Settings;
        Mark(ui.Off, !s.On);
        Mark(ui.On, s.On);
        Mark(ui.Whole, s.WholeStructure);
        Mark(ui.Here, !s.WholeStructure);
        Mark(ui.Solid, s.Solid && !s.Soft);
        Mark(ui.Soft, !s.Solid);
        Mark(ui.Both, s.Solid && s.Soft);
        ui.Distance.Text = $"{s.Distance} m";
        ui.Fill.Width = TrackWidth * Math.Sqrt((double)(s.Distance - ClearSettings.MinDistance) / (ClearSettings.MaxDistance - ClearSettings.MinDistance));
    }

    private static void Mark(Button b, bool selected)
    {
        b.FontWeight = selected ? FontWeight.Bold : FontWeight.Normal;
        b.Opacity = selected ? 1.0 : 0.55;
        b.BorderThickness = new Thickness(selected ? 2 : 0);
        b.BorderBrush = selected ? new SolidColorBrush(Color.FromRgb(120, 220, 255)) : null;
    }
}
