using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails;
using Keen.VRage.Core;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// The FLORA CONTROLLER box in the terminal when one Flora Controller block is selected: on/off, what
/// to clear, and the distance slider. It sits above the game's own settings list.
/// The settings live in the block's name. The box reads and changes them on the page the server sends
/// to every player who opens the terminal, the way the game's own settings work: the game passes the
/// change to the server. So it is the same for the host and for players who joined.
/// </summary>
internal static class FloraPanel
{
    internal static FieldInfo? InspectedBlocks;

    private sealed class Ui
    {
        public StackPanel Root = null!;
        public Button On = null!, Solid = null!, Soft = null!, Both = null!, Range = null!, Above = null!, Gps = null!;
        public Border Track = null!, Fill = null!;
        public TextBox Distance = null!;
        public TextBlock Status = null!, Warning = null!;
        public StackPanel Details = null!;
        public ClearSettings Committed;   // what the block is really set to (its name); Settings is the preview
        public bool Adopted;              // a preview waiting from before was picked up
        public object? Elements;
        public EntityId? Block;
        public BlockVisualsBlockDetailModel? Page;   // this player's copy of the block's name
        public FunctionalBlockDetailModel? Hud;     // the game's own Show on HUD switch (its page hides it for this block)
        public ClearSettings Settings;
        public bool Dragging;
        public BlockVisualsBlockDetailModel? TypingOn;   // the block whose distance is being typed right now
        public int Turn;                  // only the newest selection keeps refreshing
        public DateTime HoldStatusUntil;
    }

    private const double TrackWidth = 240;
    private static readonly ConditionalWeakTable<ItemsControl, Ui> _injected = new();
    private static WeakReference<ControlPanelViewModel>? _terminal;
    private static bool _loggedShown;

    public static void CtorPostfix(ControlPanelViewModel __instance) => _terminal = new(__instance);

    public static void ShowPostfix(TerminalInspectorViewModel __instance, List<IAccessible> inspectables)
    {
        object? elements = __instance.PropertyElements;
        BlockVisualsBlockDetailModel? page = inspectables.OfType<BlockVisualsBlockDetailModel>().FirstOrDefault();
        if (page?.BlockDefinition?.Guid != BlockPack.BlockId)
            page = null;
        FunctionalBlockDetailModel? hud = page == null ? null : inspectables.OfType<FunctionalBlockDetailModel>().FirstOrDefault();
        // Let the view bind first, then find it (retry once if the screen isn't built yet).
        Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() => Update(elements, page, hud, retry: true)), DispatcherPriority.Background);
    }

    private static EntityId? SelectedBlock()
    {
        if (_terminal == null || !_terminal.TryGetTarget(out ControlPanelViewModel? vm)
            || InspectedBlocks?.GetValue(vm) is not List<ControlPanelEntityViewModel> { Count: 1 } blocks)
            return null;
        return blocks[0].Model.EntityId;
    }

    private static void Update(object? elements, BlockVisualsBlockDetailModel? page, FunctionalBlockDetailModel? hud, bool retry)
    {
        ItemsControl? list = FindInspectorList(elements);
        if (list == null)
        {
            if (retry)
                DispatcherTimer.RunOnce(() => Hooks.Panel.Run(() => Update(elements, page, hud, retry: false)), TimeSpan.FromMilliseconds(250));
            return;
        }
        Ui? ui = GetOrInject(list, elements);
        if (ui == null)
            return;
        ui.Elements = elements;
        ui.Dragging = false;
        ui.TypingOn = null;
        ui.Block = page == null ? null : SelectedBlock();
        ui.Page = ui.Block == null ? null : page;
        ui.Hud = ui.Block == null ? null : hud;
        ui.Root.IsVisible = false;
        ++ui.Turn;
        if (ui.Block is not { } id)
        {
            RangePreview.Deselect();
            return;
        }
        ui.Settings = ui.Committed = SettingsOn(page!);
        ui.Adopted = false;
        ui.Status.Text = "";
        ui.HoldStatusUntil = default;
        ui.Root.IsVisible = true;
        Refresh(ui);
        if (!_loggedShown)
        {
            _loggedShown = true;
            Log.Write("Flora Controller settings shown in the terminal.");
        }
        // Whether its range is shown is known a moment after the selection.
        int turn = ui.Turn;
        DispatcherTimer.RunOnce(() => Hooks.Panel.Run(() => { if (turn == ui.Turn && !ui.Dragging) Refresh(ui); }), TimeSpan.FromMilliseconds(200));
        Ask(ui, id, ui.Turn);
    }

    /// <summary>A block that was just placed has no settings in its name until the server has seen it.</summary>
    private static ClearSettings SettingsOn(BlockVisualsBlockDetailModel page) =>
        ClearSettings.TryRead(page.DisplayName, out ClearSettings settings) ? settings : ClearSettings.Default;

    /// <summary>
    /// Every second while visible: picks up a change by someone else, and the counts. Only the PC that
    /// runs the world knows the counts (read on the engine thread); other players get a plain line.
    /// </summary>
    private static void Ask(Ui ui, EntityId id, int turn)
    {
        Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => Hooks.Main.Run(() =>
        {
            Clearing.PanelInfo info = Clearing.Read(id);
            Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() =>
            {
                if (turn != ui.Turn || ui.Block is not { } now || !now.Equals(id) || ui.Page is not { } page)
                    return;
                // The slider and kinds are a preview, kept on this side; only the real setting is read back.
                bool changed = false;
                if (!ui.Adopted)
                {
                    ui.Adopted = true;
                    if (info.Pending is { } pending && !ui.Dragging && ui.TypingOn == null)
                    {
                        ui.Settings = pending;   // a preview made before (Overhead View, or the terminal closed)
                        changed = true;
                    }
                }
                if (SettingsOn(page) is var committed && committed != ui.Committed)
                {
                    ui.Committed = committed;
                    changed = true;
                }
                if (changed)
                    Refresh(ui);
                if (ui.Root.IsEffectivelyVisible && ui.Root.IsAttachedToVisualTree())
                    RangePreview.Select(id, Math.Max(1, ui.Settings.Distance));   // also says: the terminal is still open
                if (DateTime.UtcNow >= ui.HoldStatusUntil)
                    ui.Status.Text = info.IsPanel ? info.Status : ui.Committed.On ? "Activated. The server does the clearing, on structures fixed in place only." : "De-Activated. Nothing is cleared.";
                DispatcherTimer.RunOnce(() => Hooks.Panel.Run(() =>
                {
                    if (ui.Root.IsVisible && ui.Root.IsAttachedToVisualTree() && ui.Block is { } still && still.Equals(id))
                        Ask(ui, id, turn);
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
            void Fit() => ui.Root.MaxWidth = scroll.Bounds.Width > 0 ? scroll.Bounds.Width : double.PositiveInfinity;   // long lines wrap at the panel's edge
            scroll.SizeChanged += (_, _) => Fit();
            Fit();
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
            ncc.CollectionChanged += (_, _) => Hooks.Panel.Run(() => { if (coll.Count == 0) { ui.Block = null; ui.Page = null; ui.Root.IsVisible = false; RangePreview.Deselect(); } });
        return ui;
    }

    // ------------------------------------------------------------ the box

    private static Ui Build()
    {
        var ui = new Ui();
        ui.On = MakeButton("Activate", () => Activate(ui), 110);
        ui.Solid = MakeButton("Solid", () => Change(ui, ui.Settings with { Solid = true, Soft = false }));
        ui.Soft = MakeButton("Soft", () => Change(ui, ui.Settings with { Solid = false, Soft = true }));
        ui.Both = MakeButton("Both", () => Change(ui, ui.Settings with { Solid = true, Soft = true }));

        // One button each, saying how it stands now.
        ui.Range = MakeButton("OFF", () => { if (ui.Block is { } id) ShowRange(ui, !RangePreview.IsOn(id)); });
        ui.Above = MakeButton("OFF", () => ShowFromAbove(ui));
        ui.Gps = MakeButton("OFF", () => { if (ui.Hud is { } hud) { hud.ShowOnHud = !hud.ShowOnHud; Refresh(ui); } });   // the game sends it to the server

        // Own slider: two plain borders, so it does not depend on the game's control styles.
        ui.Fill = new Border { Background = new SolidColorBrush(Color.FromRgb(110, 200, 90)), HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
        ui.Track = new Border
        {
            Width = TrackWidth, Height = 18, Child = ui.Fill, CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), Cursor = new Cursor(StandardCursorType.Hand),
        };
        ui.Track.PointerPressed += (_, e) => Hooks.Panel.Run(() =>
        {
            StopTyping(ui);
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
        // The game itself keeps key presses away from the ship while a TextBox has the focus.
        ui.Distance = new TextBox
        {
            Width = 64, MinWidth = 0, MinHeight = 0, Padding = new Thickness(6, 4), MaxLength = 3,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        ui.Distance.AddHandler(InputElement.TextInputEvent, (_, e) => e.Handled = e.Text?.All(char.IsAsciiDigit) != true, RoutingStrategies.Tunnel);
        ui.Distance.GotFocus += (_, _) => Hooks.Panel.Run(() =>
        {
            ui.TypingOn = ui.Page;
            Dispatcher.UIThread.Post(() => Hooks.Panel.Run(ui.Distance.SelectAll));   // after the click has placed the cursor
        });
        ui.Distance.LostFocus += (_, _) => Hooks.Panel.Run(() => ApplyTyped(ui));
        ui.Distance.AddHandler(InputElement.KeyDownEvent, (_, e) => Hooks.Panel.Run(() =>
        {
            if (e.Key is not (Key.Enter or Key.Escape))
                return;
            e.Handled = true;
            if (e.Key == Key.Enter)
                ApplyTyped(ui);
            StopTyping(ui);
        }), RoutingStrategies.Tunnel);
        Button less = MakeButton("-", () => Change(ui, ui.Settings with { Distance = Math.Max(ClearSettings.MinDistance, ui.Settings.Distance - 1) }), 30);
        Button more = MakeButton("+", () => Change(ui, ui.Settings with { Distance = Math.Min(ClearSettings.MaxDistance, ui.Settings.Distance + 1) }), 30);

        ui.Status = new TextBlock { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        ui.Warning = new TextBlock
        {
            Text = "Changes not activated yet.", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
            Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 90)),
        };
        ui.Details = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
        var gps = Row(Caption("GPS", 40), ui.Gps);
        DockPanel.SetDock(gps, Dock.Right);
        var top = new DockPanel { LastChildFill = true };
        top.Children.Add(gps);   // GPS on the right, where it was
        top.Children.Add(Caption("Remove Flora Type:", 200));
        ui.Details.Children.Add(top);
        ui.Details.Children.Add(Row(ui.Solid, ui.Soft, ui.Both));
        ui.Details.Children.Add(Note("Solid: Trees, Boulders, Rocks. Soft: Bushes, Flowers, Tall Grass."));
        ui.Details.Children.Add(Caption("Distance"));
        var max = new TextBlock { Text = $"/ {ClearSettings.MaxDistance} m", VerticalAlignment = VerticalAlignment.Center };
        // The game's style gives a TextBox bigger letters and its own height: same letters as the text beside it, same height as the buttons.
        ui.Distance.Bind(TextBox.FontSizeProperty, max.GetObservable(TextBlock.FontSizeProperty));
        foreach (Control c in new Control[] { less, more, ui.Distance })
            c.VerticalAlignment = VerticalAlignment.Stretch;
        less.VerticalContentAlignment = more.VerticalContentAlignment = VerticalAlignment.Center;
        ui.Details.Children.Add(Row(less, ui.Track, more, ui.Distance, max));
        ui.Details.Children.Add(Note($"Measured outwards from the block or structure, on every side. A block by itself at {ClearSettings.MaxDistance} m covers {2 * ClearSettings.MaxDistance} m across."));
        ui.Details.Children.Add(Note("Took too much away? Reduce the range (0 gives everything back), press Activate, save and reload."));
        if (Hooks.Range.On)
        {
            ui.Details.Children.Add(Row(Caption("Show Preview"), ui.Range));
            if (Hooks.Above.On)
            {
                ui.Details.Children.Add(Row(Caption("Overhead View"), ui.Above));
                ui.Details.Children.Add(Note("When you press Overhead View you see the range from above. Use the slider or type in the exact value for the range of coverage. Press Esc to return to the settings."));
            }
        }

        var content = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
        content.Children.Add(new TextBlock { Text = "Flora Controller", FontWeight = FontWeight.Bold, FontSize = 24 });
        content.Children.Add(Note("It can be placed by itself to clear a specified range and does not require power. Or, if placed on a structure it will clear around the entire building to the set range."));
        content.Children.Add(ui.Details);
        content.Children.Add(Row(ui.On, ui.Warning));   // choose first, then make it so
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
        ui.Root.DetachedFromVisualTree += (_, _) => RangePreview.Deselect();
        return ui;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 90)),
    };

    private static TextBlock Caption(string text, double width = 120) => new() { Text = text, Width = width, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };

    internal static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (Control c in children)
            row.Children.Add(c);
        return row;
    }

    internal static Button MakeButton(string text, Action onClick, double width = 70)
    {
        var b = new Button { Content = text, Padding = new Thickness(8, 4), MinWidth = width, HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Click += (_, _) => Hooks.Panel.Run(onClick);
        return b;
    }

    private static void Drag(Ui ui, double x)
    {
        ui.Settings = ui.Settings with { Distance = MetresAt(x / TrackWidth) };
        Refresh(ui);
    }

    /// <summary>Slider place (0 to 1) to metres. Squared: fine steps at base distances, coarse ones at track distances.</summary>
    internal static int MetresAt(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return (int)Math.Round(ClearSettings.MinDistance + (ClearSettings.MaxDistance - ClearSettings.MinDistance) * t * t);
    }

    internal static double PlaceOf(int metres) =>
        Math.Sqrt((double)(metres - ClearSettings.MinDistance) / (ClearSettings.MaxDistance - ClearSettings.MinDistance));

    /// <summary>Enter, or a click elsewhere: use the typed distance. Anything that is not a number goes back to what was set.</summary>
    private static void ApplyTyped(Ui ui)
    {
        bool sameBlock = ui.TypingOn != null && ReferenceEquals(ui.TypingOn, ui.Page);
        ui.TypingOn = null;
        if (sameBlock && int.TryParse(ui.Distance.Text, out int metres)
            && Math.Clamp(metres, ClearSettings.MinDistance, ClearSettings.MaxDistance) is var distance && distance != ui.Settings.Distance)
            Change(ui, ui.Settings with { Distance = distance });
        else
            Refresh(ui);
    }

    /// <summary>Leaves the number field; a number that was not applied yet is dropped.</summary>
    private static void StopTyping(Ui ui)
    {
        ui.TypingOn = null;
        if (ui.Distance.IsFocused)
            TopLevel.GetTopLevel(ui.Distance)?.FocusManager?.ClearFocus();
        Refresh(ui);
    }

    /// <summary>The slider or a kind: only a preview, nothing is written until Activate.</summary>
    private static void Change(Ui ui, ClearSettings settings)
    {
        if (ui.Page == null || ui.Block is not { } id)
            return;
        ui.Settings = settings;
        Refresh(ui);
        if (Dirty(ui))
            Preview.Set(id, settings);
        else
            Preview.Clear(id);   // back to the real setting: no preview left
    }

    /// <summary>Activate: the preview becomes the setting. At 0 m it gives everything back (De-Activated).</summary>
    private static void Activate(Ui ui)
    {
        if (ui.Page is not { } page || ui.Block is not { } id)
            return;
        StopTyping(ui);
        ClearSettings settings = ui.Settings with { On = ui.Settings.Distance > 0, Old = SettingsOn(page).Old };   // the box may hold a stale mark
        ui.Settings = ui.Committed = settings;
        ui.Status.Text = settings.On ? "Starting..." : "De-Activated. Nothing is cleared.";
        ui.HoldStatusUntil = DateTime.UtcNow.AddSeconds(1.5);
        Preview.Clear(id);
        if (RangePreview.IsOn(id))
            RangePreview.Show(id, false);   // Activate also turns Show Preview off
        Refresh(ui);
        page.DisplayName = settings.WriteTo(page.DisplayName);   // the game sends it to the server
        Clearing.ActivatePressed();   // vehicle toast, once the server has the new setting
    }

    /// <summary>Does the preview differ from what the block is really set to?</summary>
    private static bool Dirty(Ui ui) =>
        ui.Settings with { On = false, Old = false } != ui.Committed with { On = false, Old = false };

    private static void ShowRange(Ui ui, bool on)
    {
        if (ui.Block is not { } id)
            return;
        RangePreview.Show(id, on);
        Refresh(ui);
    }

    /// <summary>The net from above. The terminal closes as soon as the net is laid (about 2 seconds for new ground).</summary>
    private static void ShowFromAbove(Ui ui)
    {
        if (ui.Block is not { } id || !RangePreview.IsOn(id))
            return;
        Say("Laying the net...");
        RangePreview.AskView(id, text => Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() => Say(text))));

        void Say(string text)
        {
            ui.Status.Text = text;
            ui.HoldStatusUntil = DateTime.UtcNow.AddSeconds(10);
        }
    }

    private static void Refresh(Ui ui)
    {
        ClearSettings s = ui.Settings;
        bool dirty = Dirty(ui);
        Mark(ui.On, dirty);
        ui.Warning.IsVisible = dirty;
        Mark(ui.Solid, s.Solid && !s.Soft);
        Mark(ui.Soft, !s.Solid);
        Mark(ui.Both, s.Solid && s.Soft);
        if (ui.Block is { } id)
        {
            Switch(ui.Range, RangePreview.IsOn(id));
            Switch(ui.Above, TopView.IsOpen);
            ui.Above.IsEnabled = RangePreview.IsOn(id);   // Overhead View needs Show Preview on: greyed out without it
            if (!ui.Above.IsEnabled)
                ui.Above.Opacity = 0.3;
            Switch(ui.Gps, ui.Hud?.ShowOnHud == true);
            RangePreview.Select(id, Math.Max(1, s.Distance));   // follows the slider (the net needs at least 1 m)
        }
        if (ui.TypingOn == null)
            ui.Distance.Text = s.Distance.ToString();
        ui.Fill.Width = TrackWidth * PlaceOf(s.Distance);
    }

    private static void Switch(Button b, bool on)
    {
        b.Content = on ? "ON" : "OFF";
        Mark(b, on);
    }

    internal static void Mark(Button b, bool selected)
    {
        b.FontWeight = selected ? FontWeight.Bold : FontWeight.Normal;
        b.Opacity = selected ? 1.0 : 0.55;
        b.BorderThickness = new Thickness(selected ? 2 : 0);
        b.BorderBrush = selected ? new SolidColorBrush(Color.FromRgb(120, 220, 255)) : null;
    }
}
