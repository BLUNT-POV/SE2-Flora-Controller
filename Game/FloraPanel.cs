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
        public Button On = null!, Solid = null!, Soft = null!, Both = null!, Range = null!, Above = null!, Gps = null!, Undo = null!, Admin = null!, RightAway = null!, AfterReload = null!;
        public StackPanel MainPage = null!, AdminPage = null!;
        public bool Later;                // the Admin choice, as the world has it
        public DateTime HoldLaterUntil;
        public Border Track = null!, Fill = null!;
        public TextBox Distance = null!;
        public TextBlock StatusHead = null!, Status = null!, WarnChanges = null!, WarnVehicle = null!, WarnBlocks = null!;
        public bool Held;                 // blocks keep flora away here, also with no change waiting (Show Preview on)
        public ItemsControl Rows = null!; // the game's own rows for the block, below the box
        public StackPanel Details = null!;
        public LayoutTransformControl Grown = null!;   // everything in the box, drawn larger when there is room
        public double Growth = 1;
        public DockPanel Warnings = null!, ActivateRow = null!;
        public ClearSettings Committed;   // what the block is really set to (its name); Settings is the preview
        public bool Adopted;              // a preview waiting from before was picked up
        public object? Elements;
        public EntityId? Block;
        public BlockVisualsBlockDetailModel? Page;   // this player's copy of the block's name
        public FunctionalBlockDetailModel? Hud;     // the game's own Show on HUD switch: the GPS button is the same one, so its row is hidden
        public ClearSettings Settings;
        public bool Dragging;
        public BlockVisualsBlockDetailModel? TypingOn;   // the block whose distance is being typed right now
        public int Turn;                  // only the newest selection keeps refreshing
        public DateTime HoldStatusUntil;
    }

    private const double TrackWidth = 240, ButtonHeight = 40, SliderHeight = 30, SmallText = 16;   // 40: the game draws a button's frame at least that high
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
        ui.Held = false;
        ui.Rows.IsVisible = ui.Hud == null;   // Show On HUD is all there is, and GPS does that
        ui.Root.IsVisible = false;
        ++ui.Turn;
        if (ui.Block is not { } id)
        {
            RangePreview.Deselect();
            return;
        }
        ui.Settings = ui.Committed = SettingsOn(page!);
        ui.Adopted = false;
        ui.Admin.IsVisible = false;   // until this PC turns out to run the world
        ShowAdmin(ui, false);
        SetStatus(ui, "");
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
                    SetStatus(ui, info.IsPanel ? info.Status : ui.Committed.On ? "Status: Active\nThe server does the clearing, on structures fixed in place only." : "Status: Not active");
                ui.Held = info.Held;
                ui.Admin.IsVisible = MayAdmin(info);
                if (!ui.Admin.IsVisible)
                    ShowAdmin(ui, false);
                if (DateTime.UtcNow >= ui.HoldLaterUntil)
                    MarkLater(ui, info.Later);
                ShowWarning(ui, Dirty(ui));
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
        ui.Rows = list;
        if (list.Parent is ScrollViewer scroll)
        {
            scroll.Content = null;
            var wrapper = new StackPanel { Orientation = Orientation.Vertical };
            wrapper.Children.Add(ui.Root);
            wrapper.Children.Add(list);
            scroll.Content = wrapper;
            void Fit()
            {
                ui.Root.MaxWidth = scroll.Bounds.Width > 0 ? scroll.Bounds.Width : double.PositiveInfinity;   // long lines wrap at the panel's edge
                ((Border)ui.Root.Children[0]).MinHeight = Math.Max(0, Math.Floor(scroll.Bounds.Height - ui.Root.Margin.Top - ui.Root.Margin.Bottom));   // the frame runs to the bottom
                Grow(ui, scroll);
            }
            // The game gives this area a fixed 545 px in the middle of a taller row (user 2026-12-22: gaps above and below).
            // With a Flora Controller selected it fills the row, at every HUD size; any other block gets the game's height back.
            double gameHeight = scroll.Height;
            VerticalAlignment gameAlignment = scroll.VerticalAlignment;
            Thickness gameMargin = scroll.Margin;
            var lower = new Thickness(gameMargin.Left, gameMargin.Top, gameMargin.Right, gameMargin.Bottom - 8);   // over the game's 8 px empty row: level with the panels left and right
            ui.Root.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.IsVisibleProperty)
                    Hooks.Panel.Run(() => (scroll.Height, scroll.VerticalAlignment, scroll.Margin) =
                        ui.Root.IsVisible ? (double.NaN, VerticalAlignment.Stretch, lower) : (gameHeight, gameAlignment, gameMargin));
            };
            scroll.SizeChanged += (_, _) => Fit();
            Fit();
            ui.Root.SizeChanged += (_, _) => Dispatcher.UIThread.Post(() => Hooks.Panel.Run(() => LogFit(ui, scroll)), DispatcherPriority.Background);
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
            ncc.CollectionChanged += (_, _) => Hooks.Panel.Run(() => { if (coll.Count == 0) { ui.Block = null; ui.Page = null; ui.Root.IsVisible = false; ui.Rows.IsVisible = true; RangePreview.Deselect(); } });
        return ui;
    }

    /// <summary>First line bold, the rest below it.</summary>
    private static void SetStatus(Ui ui, string text)
    {
        string[] parts = text.Split('\n', 2);
        ui.StatusHead.Text = parts[0];
        ui.Status.Text = parts.Length > 1 ? parts[1] : "";
        ui.Status.IsVisible = parts.Length > 1;
    }

    private const double MostGrowth = 1.5;   // 16 -> 24, about the game's own letters in this window

    /// <summary>GPS HUD Control draws the window smaller at 75 / 50 % but gives it more height: use that height for larger
    /// letters and buttons (user 2026-12-22: too small to read). The largest size at which everything still fits.</summary>
    private static void Grow(Ui ui, ScrollViewer scroll)
    {
        var frame = (Border)ui.Root.Children[0];
        double width = scroll.Bounds.Width - scroll.Padding.Left - scroll.Padding.Right - ui.Root.Margin.Left - ui.Root.Margin.Right - 22;   // 22: the frame's own padding and lines
        double height = frame.MinHeight - 22;
        if (!ui.Root.IsVisible || !double.IsNaN(scroll.Height) || width <= 0 || height <= 0)
            return;
        // Measured with the longest status and all three warnings, so the size stays the same whatever they say now.
        var texts = (ui.StatusHead.Text, ui.Status.Text);
        Control[] warnings = { ui.Warnings, ui.WarnChanges, ui.WarnVehicle, ui.WarnBlocks };
        bool[] shown = warnings.Select(w => w.IsVisible).ToArray();
        bool admin = ui.AdminPage.IsVisible;
        ShowAdmin(ui, false);
        foreach (Control w in warnings)
            w.IsVisible = true;
        SetStatus(ui, "Status: Active\nCleared within 125 m:\n• Solid: 1\n• Soft: 1\n• Total: 1");
        ui.ActivateRow.MinHeight = 0;
        double growth = MostGrowth;
        for (; growth > 0.85; growth = Math.Round(growth - 0.05, 2))
        {
            ui.Grown.LayoutTransform = new ScaleTransform(growth, growth);
            ui.Grown.Measure(new Size(width, double.PositiveInfinity));
            if (ui.Grown.DesiredSize.Height <= height)
                break;
        }
        ui.ActivateRow.MinHeight = ui.ActivateRow.DesiredSize.Height;   // as high as with all three warnings, at this letter size
        (ui.StatusHead.Text, ui.Status.Text) = texts;
        for (int i = 0; i < warnings.Length; i++)
            warnings[i].IsVisible = shown[i];
        ShowAdmin(ui, admin);
        ui.Growth = growth;
        ui.Grown.LayoutTransform = growth != 1 ? new ScaleTransform(growth, growth) : null;
        ui.Grown.InvalidateMeasure();
        frame.InvalidateMeasure();
    }

    private static string _lastFit = "";

    /// <summary>Does the box fit without scrolling? GPS HUD Control shrinks the whole window, so the box itself must not
    /// follow the HUD size a second time; it only gets more height at 75 / 50 %.</summary>
    private static void LogFit(Ui ui, ScrollViewer scroll)
    {
        if (!ui.Root.IsVisible || scroll.Viewport.Height <= 0)
            return;
        string fit = $"Box at HUD size {SE2Ecosystem.HudScale.Percent} %: {scroll.Extent.Height:0} px high, {scroll.Viewport.Height:0} px visible, letters {SmallText * ui.Growth:0.#} (seen as {SmallText * ui.Growth * SE2Ecosystem.HudScale.Factor:0.#}), "
            + (scroll.Extent.Height > scroll.Viewport.Height + 1 ? "SCROLLS" : "fits") + ".";
        if (fit == _lastFit)
            return;
        _lastFit = fit;
        Log.Write(fit);
    }

    // ------------------------------------------------------------ the box

    private static Ui Build()
    {
        var ui = new Ui();
        ui.On = MakeButton("Activate", () => Activate(ui), 110);
        ui.Undo = MakeButton("Undo", () => Undo(ui), 110);
        ui.Admin = MakeButton("Admin", () => ShowAdmin(ui, !ui.AdminPage.IsVisible), 90);
        ui.RightAway = MakeButton("Right away", () => SetLater(ui, false), 120);
        ui.AfterReload = MakeButton("After reload", () => SetLater(ui, true), 120);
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

        ui.StatusHead = new TextBlock { FontSize = SmallText, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
        ui.Status = new TextBlock { FontSize = SmallText, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        // "Warnings:" with the bullets beside it, on the same line as the first.
        ui.WarnVehicle = Red("• Vehicle in the area: move it before you Activate.");
        ui.WarnBlocks = Red("• Blocks in the way: some flora won't come back.");
        TextBlock head = Red("Warnings:");
        head.FontWeight = FontWeight.Bold;
        head.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(head, Dock.Left);
        var bullets = new StackPanel { Orientation = Orientation.Vertical };
        bullets.Children.Add(ui.WarnChanges = Red("• Changes not activated yet."));
        bullets.Children.Add(ui.WarnVehicle);
        bullets.Children.Add(ui.WarnBlocks);
        ui.Warnings = new DockPanel { LastChildFill = true, Margin = new Thickness(12, 0, 0, 0), IsVisible = false };
        ui.Warnings.Children.Add(head);
        ui.Warnings.Children.Add(bullets);
        // Smaller letters than the game's buttons, so the box fits without scrolling (user 2026-12-22). The Overhead View bar keeps the big ones.
        foreach (Button b in new[] { ui.On, ui.Solid, ui.Soft, ui.Both, ui.Range, ui.Above, ui.Gps, less, more, ui.Undo, ui.Admin, ui.RightAway, ui.AfterReload })
            (b.FontSize, b.MinHeight, b.Height, b.Padding, b.VerticalContentAlignment) = (18, 0, ButtonHeight, new Thickness(8, 0), VerticalAlignment.Center);
        foreach (Button b in new[] { less, more, ui.Undo, ui.Admin })
        {
            b.Height = SliderHeight;
            b.TemplateApplied += (_, e) => Hooks.Panel.Run(() =>   // the game's frame is at least 40 high; without this its top and bottom lines are cut off
            {
                if (e.NameScope.Find<Control>("PART_Border") is { } line)
                    line.MinHeight = 0;
            });
        }
        (ui.Distance.Height, ui.Distance.Padding) = (SliderHeight, new Thickness(6, 0));
        ScrollViewer.SetVerticalScrollBarVisibility(ui.Distance, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);   // as the game's own input fields: its scroll bar covered the last digit
        ui.Details = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
        var gps = Row(Caption("GPS", 40), ui.Gps);
        DockPanel.SetDock(gps, Dock.Right);
        var top = new DockPanel { LastChildFill = true };
        top.Children.Add(gps);   // GPS on the right, where it was
        top.Children.Add(Caption("Remove Flora Type:", 200));
        ui.Details.Children.Add(top);
        ui.Details.Children.Add(Row(ui.Solid, ui.Soft, ui.Both));
        ui.Details.Children.Add(Note("Solid: Trees, Boulders, Rocks. Soft: Bushes, Flowers, Tall Grass."));
        var max = new TextBlock { Text = $"/ {ClearSettings.MaxDistance} m", VerticalAlignment = VerticalAlignment.Center };
        // The game's style gives a TextBox bigger letters and its own height: same letters as the text beside it, same height as the buttons.
        ui.Distance.Bind(TextBox.FontSizeProperty, max.GetObservable(TextBlock.FontSizeProperty));
        foreach (Control c in new Control[] { less, more, ui.Distance })
            c.VerticalAlignment = VerticalAlignment.Stretch;
        less.VerticalContentAlignment = more.VerticalContentAlignment = VerticalAlignment.Center;
        ui.Details.Children.Add(Row(Caption("Distance", double.NaN), less, ui.Track, more, ui.Distance, max));
        ui.Details.Children.Add(Note($"Measured outwards on every side; 0 is only the block or building itself. A block by itself at {ClearSettings.MaxDistance} m covers {2 * ClearSettings.MaxDistance} m across."));
        ui.Details.Children.Add(Note("Too much gone? Reduce the range and Activate, or Undo it all."));
        if (Hooks.Range.On)
        {
            ui.Details.Children.Add(Row(Caption("Show Preview"), ui.Range));
            if (Hooks.Above.On)
            {
                ui.Details.Children.Add(Row(Caption("Overhead View"), ui.Above));
                ui.Details.Children.Add(Note("When you press Overhead View you see the range from above. Use the slider or type in the exact value for the range of coverage. Press Esc to return to the settings."));
            }
        }

        var content = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
        var title = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(ui.Admin, Dock.Right);
        title.Children.Add(ui.Admin);
        title.Children.Add(new TextBlock { Text = "Flora Controller", FontWeight = FontWeight.Bold, FontSize = 24 });
        var both = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
        both.Children.Add(title);
        both.Children.Add(ui.MainPage = content);
        both.Children.Add(ui.AdminPage = BuildAdmin(ui));
        content.Children.Add(Note("It can be placed by itself to clear a specified range and does not require power. Or, if placed on a structure it will clear around the entire building to the set range."));
        content.Children.Add(ui.Details);
        // Choose first, then make it so. Grow keeps room for all three warnings, so the status below never moves (user 2026-12-22).
        ui.On.VerticalAlignment = VerticalAlignment.Top;
        var activate = ui.ActivateRow = new DockPanel { LastChildFill = true };
        ui.Undo.VerticalAlignment = VerticalAlignment.Top;
        var presses = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        presses.Children.Add(ui.On);
        presses.Children.Add(ui.Undo);
        DockPanel.SetDock(presses, Dock.Left);
        activate.Children.Add(presses);
        activate.Children.Add(ui.Warnings);
        content.Children.Add(activate);
        var status = new StackPanel { Orientation = Orientation.Vertical };
        status.Children.Add(ui.StatusHead);
        status.Children.Add(ui.Status);
        content.Children.Add(status);

        ui.Root = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 4, 10, 0), IsVisible = false };
        ui.Root.Children.Add(new Border
        {
            Child = ui.Grown = new LayoutTransformControl { Child = both, VerticalAlignment = VerticalAlignment.Top },
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(220, 20, 22, 26)),   // same dark plate as the Pathfinder question box
        });
        ui.Root.DetachedFromVisualTree += (_, _) => RangePreview.Deselect();
        return ui;
    }

    // ------------------------------------------------------------ the Admin page (user go 2026-12-24)

    /// <summary>Who gets the Admin page: the PC that runs the world. The game's own admin check (CoreValidators.HasAdminAccess)
    /// says yes to everybody in 4.1.1.97; once it means something, ask it here.</summary>
    private static bool MayAdmin(Clearing.PanelInfo info) => info.IsPanel;

    private static StackPanel BuildAdmin(Ui ui)
    {
        var page = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8, IsVisible = false };
        page.Children.Add(new TextBlock { Text = "Admin", FontWeight = FontWeight.Bold });
        page.Children.Add(Row(Caption("Flora returns:", 130), ui.RightAway, ui.AfterReload));
        page.Children.Add(Note("When someone presses Undo, or reduces the range and presses Activate."));
        page.Children.Add(Note("Right away: the flora is back at once. After reload: only when the world has been saved and loaded again, so no trees appear in the middle of a fight."));
        page.Children.Add(Note("One choice for the whole world, saved with it. Only whoever runs the world sees this page."));
        return page;
    }

    private static void ShowAdmin(Ui ui, bool on)
    {
        ui.AdminPage.IsVisible = on;
        ui.MainPage.IsVisible = !on;
        ui.Admin.Content = on ? "Back" : "Admin";
    }

    private static void MarkLater(Ui ui, bool later)
    {
        ui.Later = later;
        Mark(ui.RightAway, !later);
        Mark(ui.AfterReload, later);
    }

    private static void SetLater(Ui ui, bool later)
    {
        MarkLater(ui, later);
        ui.HoldLaterUntil = DateTime.UtcNow.AddSeconds(1.5);   // the answer on its way may still be the old one
        Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => Hooks.Main.Run(() => Clearing.SetLater(later)));
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = SmallText, TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 90)),
    };

    private static TextBlock Red(string text) => new()
    {
        Text = text, FontSize = SmallText, TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(255, 80, 80)),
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

    /// <summary>Activate: the preview becomes the setting. 0 m is a distance like any other: only the block or building itself. Undo gives everything back.</summary>
    private static void Activate(Ui ui)
    {
        if (ui.Page is not { } page || ui.Block is not { } id)
            return;
        StopTyping(ui);
        ClearSettings settings = ui.Settings with { On = true, Undone = false, Old = SettingsOn(page).Old };   // the box may hold a stale mark
        Commit(ui, page, id, settings, "Status: Starting...");
    }

    /// <summary>As if the block were deleted, but it stays: everything it cleared comes back, inside the building too, and it is
    /// De-Activated at the starting range (user go 2026-12-24). A waiting preview simply ends.</summary>
    private static void Undo(Ui ui)
    {
        if (ui.Page is not { } page || ui.Block is not { } id)
            return;
        StopTyping(ui);
        Commit(ui, page, id, ClearSettings.Default with { Undone = true, Old = SettingsOn(page).Old }, "Status: Not active");
    }

    private static void Commit(Ui ui, BlockVisualsBlockDetailModel page, EntityId id, ClearSettings settings, string status)
    {
        ui.Settings = ui.Committed = settings;
        SetStatus(ui, status);
        ui.HoldStatusUntil = DateTime.UtcNow.AddSeconds(1.5);
        Preview.Clear(id);
        if (RangePreview.IsOn(id))
            RangePreview.Show(id, false);   // Activate also turns Show Preview off
        Refresh(ui);
        page.DisplayName = settings.WriteTo(page.DisplayName);   // the game sends it to the server
    }

    /// <summary>Does the preview differ from what the block is really set to?</summary>
    private static bool Dirty(Ui ui) =>
        ui.Settings with { On = false, Old = false, Undone = false } != ui.Committed with { On = false, Old = false, Undone = false };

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
            SetStatus(ui, text);
            ui.HoldStatusUntil = DateTime.UtcNow.AddSeconds(10);
        }
    }

    /// <summary>The red Warnings next to Activate (user 2026-12-22). Each line only when it applies; with no change waiting only the blocks line, while Show Preview is on.</summary>
    private static void ShowWarning(Ui ui, bool dirty)
    {
        InTheWay.Result? way = dirty ? InTheWay.Now : null;
        bool held = dirty ? way?.Blocks == true : ui.Held && ui.Block is { } id && RangePreview.IsOn(id);
        ui.Warnings.IsVisible = dirty || held;
        ui.WarnChanges.IsVisible = dirty;
        ui.WarnVehicle.IsVisible = way?.Vehicle == true;
        ui.WarnBlocks.IsVisible = held;
    }

    private static void Refresh(Ui ui)
    {
        ClearSettings s = ui.Settings;
        bool dirty = Dirty(ui);
        Mark(ui.On, dirty);
        ui.Undo.IsEnabled = !ui.Committed.Undone;   // done already
        ui.Undo.Opacity = ui.Undo.IsEnabled ? 1 : 0.3;
        ShowWarning(ui, dirty);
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
