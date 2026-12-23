using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.CameraSystems;
using Keen.Game2.Client.GameSystems.Interaction;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.UI.InGame;
using Keen.Game2.Client.UI.Library;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Client.WorldObjects.Shared;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.UI.EngineComponents;
using Keen.VRage.UI.Screens;
using SE2Core;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2FloraController.Game;

/// <summary>
/// The net from above: the game's camera hangs at one fixed height straight above the block, high enough for
/// the largest distance. A game screen with just the distance bar lies over the world meanwhile: the game then sends no keys or mouse to the
/// character or its tools, and Esc closes that screen (not the game menu), gives the camera back and opens the settings again.
/// RangePreview decides when it opens and hands over the border; this class owns the screen and the camera.
/// </summary>
internal static class TopView
{
    private const double Height = 300;      // metres above the block, for a block by itself
    private const double Spare = 1.3;       // a wide structure needs more: this much space round its largest net
    private const double OverTop = 5;       // metres the camera stays above the structure's highest point

    /// <summary>What to look at. Top, Wide: metres the structure sticks out above the block and to the sides.</summary>
    internal sealed record Target(string Name, Vector3D Block, Vector3 Up, double Top, double Wide, RangeLook Look, int Distance, bool Solid, bool Soft);   // Distance, Solid, Soft: the preview (or the setting) when it opens

    private sealed class View
    {
        public required Session World;
        public required Target Target;
        public IDisposable? Screen;            // UI thread, like the next one
        public (Entity Target, Entity? Player, TerminalScreenId Page)? Terminal;   // to go back to
        public bool? UiWas;                    // was the game's HUD switched on
        public CameraComponent? Camera;        // engine thread, like everything below
        public WorldTransform Before;          // the camera as the player had it
        public Vector3D? Character;
        public Vector3D Place;
        public long PlacedMs;
        public bool Checked;
    }

    private static volatile View? _view;

    /// <summary>True from opening until the camera is handed back: the net is then drawn through trees.</summary>
    public static bool IsOpen => _view != null;

    /// <summary>Closes the terminal and opens the view. Any thread.</summary>
    public static void Open(Target target)
    {
        if (Sessions.Client is not { } world || _view != null)
        {
            RangePreview.ViewClosed();
            return;
        }
        var view = new View { World = world, Target = target };
        _view = view;
        Dispatcher.UIThread.Post(() => Try(view, () =>
        {
            if (!ReferenceEquals(_view, view))
                return;
            SharedUIComponent screens = SharedUi();
            if (screens.TryGetTopScreenNeedingInput() is TerminalScreenViewModel { Interacted: { } used, SelectedSubScreen: { } page } terminal)
                view.Terminal = (used, terminal.Interactor, page.Id);
            else
                Log.Write("Top view: the open terminal was not found, Esc will go back to the game instead.");
            world.SessionComponents.Components.OfType<SessionInGameUISessionComponent>().First().CloseTerminalScreen();
            var screen = (ScreenHandle)screens.CreateScreen<TopViewScreen>(new TopViewModel(target.Distance, target.Solid, target.Soft), showCursor: true, waitForResources: false);
            view.Screen = screen;
            // The game's own switch for everything on the screen, markers included; this screen is exempt (IAlwaysVisible).
            IScreenManager all = Singleton<VRageCore>.Instance.Engine.Get<UIEngineComponent>().ScreenManager;
            view.UiWas = all.UIVisible;
            all.UIVisible = false;
            screen.OnDisposing += _ => Close(view, "closed by the game");
            OnEngine(view, () => Place(view));
        }));
    }

    /// <summary>Esc or the ESC button (UI thread): back to the settings the player came from.</summary>
    public static void Leave(string why)
    {
        if (_view is not { } view)
            return;
        Close(view, why);
        // A moment later: this screen is gone then, and Esc is up again.
        DispatcherTimer.RunOnce(async () =>
        {
            try
            {
                if (view.Terminal is not { } back || !ReferenceEquals(view.World, Sessions.Client) || _view != null || back.Target.Scene == null)
                    return;
                var opened = await view.World.SessionComponents.Components.OfType<TerminalControllerSessionComponent>().First()
                    .OpenTerminal(new PlayerKeybindsInputHandlerDefinition.TerminalScreenIdSelection(back.Page), back.Target, back.Player);
                Log.Write($"Top view: settings opened again: {opened != null}.");
            }
            catch (Exception ex) { Log.Write($"Top view: opening the settings again failed: {ex}"); }
        }, TimeSpan.FromMilliseconds(150));
    }

    public static void Close(string why)
    {
        if (_view is { } view)
            Close(view, why);
    }

    /// <summary>The world is about to be destroyed, or the game exits: everything back right now.</summary>
    public static void Stop()
    {
        if (_view is not { } view)
            return;
        _view = null;
        RangePreview.ViewClosed();
        GiveBack(view, "the world closes");
        Dispatcher.UIThread.Post(() => CloseScreen(view));
    }

    private static void Close(View view, string why)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _view, null, view), view))
            return;   // already closed
        RangePreview.ViewClosed();
        Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => GiveBack(view, why));
        Dispatcher.UIThread.Post(() => CloseScreen(view));
    }

    private static void CloseScreen(View view)
    {
        try
        {
            if (view.UiWas is { } was)
            {
                view.UiWas = null;
                Singleton<VRageCore>.Instance.Engine.Get<UIEngineComponent>().ScreenManager.UIVisible = was;
                Log.Write($"Top view: HUD back as it was: {(was ? "on" : "off")}, the game's HUD setting: {Singleton<VRageCore>.Instance.Engine.Get<UIEngineComponent>().ScreenManager.VisibilityState}.");
            }
        }
        catch (Exception ex) { Log.Write($"Top view: bringing the HUD back failed: {ex}"); }
        try { view.Screen?.Dispose(); }   // does nothing if it is closing already
        catch (Exception ex) { Log.Write($"Top view: closing the screen failed: {ex}"); }
    }

    private static void OnEngine(View view, Action action) =>
        Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() => Try(view, () =>
        {
            if (ReferenceEquals(_view, view))
                action();
        }));

    /// <summary>Whatever goes wrong: the player gets the normal view back.</summary>
    private static void Try(View view, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            Log.Write($"Top view failed: {ex}");
            Close(view, "failed");
        }
    }

    private static SharedUIComponent SharedUi()
    {
        var core = (GameCoreScene)Singleton<VRageCore>.Instance.Engine.Scene.UserObject!;
        foreach (Entity e in core.Entities)
            if (e.TryGet<SharedUIComponent>() is { } ui)
                return ui;
        throw new InvalidOperationException("The game's screens were not found.");
    }

    // ------------------------------------------------------------ the camera (engine thread)

    private static void Place(View view)
    {
        ICameraSystem system = view.World.SessionComponents.Components.OfType<ClientPlayersSessionComponent>().First().LocalPlayerController.CameraSystem;
        Target target = view.Target;
        Vector3 up = target.Up;
        CameraComponent camera = system.RenderCameraEntity.Get<CameraComponent>();
        view.Before = camera.Entity.Data.GetWorldTransform();
        view.Character = system.ObservedEntity?.Data.GetWorldTransform().Position;
        Vector3 facing = Level(view.Before.Orientation * Vector3.Forward, up);
        if (facing.Length() < 0.1f)   // looking straight down or up: the top of the screen then
            facing = Level(view.Before.Orientation * Vector3.Up, up);
        facing = Vector3.Normalize(facing);
        view.Camera = camera;   // from here on there is something to give back

        double height = Math.Max(HeightFor(camera, target.Wide), target.Top + OverTop);
        view.Place = target.Block + (Vector3D)(up * (float)height);
        camera.SetTransformOverride(new WorldTransform(view.Place, Quaternion.CreateFromForwardUp(-up, facing)));
        camera.SetNextTransitionNonSmooth();
        view.PlacedMs = Environment.TickCount64;
        Log.Write($"Top view STARTED on '{target.Name}': distance {target.Look.Distance} m, camera fixed {height:F0} m above the block, "
            + $"field of view {camera.FieldOfView * 180 / Math.PI:F0} degrees top to bottom, screen {camera.Resolution.X} x {camera.Resolution.Y}.");
    }

    private static double HeightFor(CameraComponent camera, double wide) =>
        Math.Max(Height, Spare * (wide + ClearSettings.MaxDistance) / (Math.Tan(camera.FieldOfView / 2) * Math.Min(1, camera.AspectRatio)));

    /// <summary>How far from the block the corners of the screen are, in metres on level ground and a little more.</summary>
    public static double Sees(Session world, double wide)
    {
        CameraComponent camera = world.SessionComponents.Components.OfType<ClientPlayersSessionComponent>().First().LocalPlayerController.CameraSystem.RenderCameraEntity.Get<CameraComponent>();
        double tall = Math.Tan(camera.FieldOfView / 2), aside = tall * camera.AspectRatio;
        return 1.1 * HeightFor(camera, wide) * Math.Sqrt(tall * tall + aside * aside);
    }

    private static Vector3 Level(Vector3 v, Vector3 up) => v - up * Vector3.Dot(v, up);

    /// <summary>Every drawn frame: is the picture really taken from there? Written to the log once.</summary>
    public static void Check(Vector3D camera)
    {
        if (_view is not { Camera: not null, Checked: false } view || Environment.TickCount64 - view.PlacedMs < 500)
            return;
        view.Checked = true;
        Log.Write($"Top view: the picture is taken {(camera - view.Place).Length():F1} m from where the camera was put.");
    }

    private static void GiveBack(View view, string why)
    {
        if (view.Camera is not { } camera)
        {
            Log.Write($"Top view ended before the camera moved: {why}.");
            return;
        }
        try
        {
            view.Camera = null;
            if (camera.Entity?.Scene == null)
            {
                Log.Write($"Top view ended: {why}. The camera was gone already.");
                return;
            }
            camera.SetTransformOverride(null);
            camera.Entity.Data.SetWorldTransform(view.Before);   // the game moves it on from here
            camera.SetNextTransitionNonSmooth();
            Vector3D? now = view.World.SessionComponents.Components.OfType<ClientPlayersSessionComponent>().FirstOrDefault()?.LocalPlayerController?.CameraSystem.ObservedEntity?.Data.GetWorldTransform().Position;
            Log.Write($"Top view ENDED: {why}. Camera given back"
                + (now is { } there && view.Character is { } was ? $"; the character moved {(there - was).Length():F2} m meanwhile." : "."));
        }
        catch (Exception ex)
        {
            Log.Write($"Top view: giving the camera back failed: {ex}");
        }
    }
}

/// <summary>The screen over the world: only the distance bar at the bottom. Public with a plain constructor: the game creates it.</summary>
public sealed class TopViewScreen : ScreenView, IAlwaysVisible
{
    private const double TrackWidth = 400;
    private readonly Border _fill, _track;
    private readonly TextBox _text;
    private int _metres;
    private bool _dragging, _solid = true, _soft;
    private readonly Button _solidButton, _softButton, _bothButton;

    public TopViewScreen()
    {
        // Solid / Soft / Both, like the terminal's: only a preview until Activate.
        _solidButton = FloraPanel.MakeButton("Solid", () => Kinds(true, false));
        _softButton = FloraPanel.MakeButton("Soft", () => Kinds(false, true));
        _bothButton = FloraPanel.MakeButton("Both", () => Kinds(true, true));
        _fill = new Border { Background = new SolidColorBrush(Color.FromRgb(110, 200, 90)), HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
        _track = new Border
        {
            Width = TrackWidth, Height = 22, Child = _fill, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), Cursor = new Cursor(StandardCursorType.Hand),
        };
        _track.PointerPressed += (_, e) =>
        {
            _dragging = true;
            e.Pointer.Capture(_track);
            e.Handled = true;
            Set(FloraPanel.MetresAt(e.GetPosition(_track).X / TrackWidth), letGo: false);
        };
        _track.PointerMoved += (_, e) =>
        {
            if (_dragging)
                Set(FloraPanel.MetresAt(e.GetPosition(_track).X / TrackWidth), letGo: false);
        };
        _track.PointerReleased += (_, e) => e.Pointer.Capture(null);
        _track.PointerCaptureLost += (_, _) =>   // let go, or the mouse was taken away
        {
            if (!_dragging)
                return;
            _dragging = false;
            Set(_metres, letGo: true);
        };
        _text = new TextBox
        {
            Width = 64, MinWidth = 0, MinHeight = 0, Padding = new Thickness(6, 4), MaxLength = 3,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
        };
        _text.AddHandler(InputElement.TextInputEvent, (_, e) => e.Handled = e.Text?.All(char.IsAsciiDigit) != true, RoutingStrategies.Tunnel);
        _text.GotFocus += (_, _) => Dispatcher.UIThread.Post(_text.SelectAll);   // after the click has placed the cursor
        _text.LostFocus += (_, _) => Typed();
        _text.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            Typed();
            _text.SelectAll();
        }, RoutingStrategies.Tunnel);
        var max = new TextBlock { Text = $"/ {ClearSettings.MaxDistance} m", VerticalAlignment = VerticalAlignment.Center };
        _text.Bind(TextBox.FontSizeProperty, max.GetObservable(TextBlock.FontSizeProperty));
        StackPanel row = FloraPanel.Row(
            _solidButton, _softButton, _bothButton,
            FloraPanel.MakeButton("-", () => Set(_metres - 1, letGo: true), 30), _track,
            FloraPanel.MakeButton("+", () => Set(_metres + 1, letGo: true), 30), _text, max,
            FloraPanel.MakeButton("ESC", () => TopView.Leave("the ESC button was pressed")));
        Content = new Border
        {
            Child = row, Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 40), CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(220, 20, 22, 26)),
        };
        // Ecosystem: the bar follows GPS HUD Control's HUD size, shrunk towards the bottom middle, where it stands.
        double size = SE2Ecosystem.HudScale.Factor;
        ((Border)Content).RenderTransformOrigin = new RelativePoint(0.5, 1, RelativeUnit.Relative);
        ((Border)Content).RenderTransform = new ScaleTransform(size, size);
        ScrollViewer.SetVerticalScrollBarVisibility(_text, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);   // never a scroll bar over the digits
        TakeOver();
        DataContextChanged += (_, _) => TakeOver();
    }

    private void TakeOver()
    {
        if (DataContext is not TopViewModel model)
            return;
        model.Finish = Typed;
        _metres = model.Distance;
        (_solid, _soft) = (model.Solid, model.Soft);
        Draw();
    }

    private void Kinds(bool solid, bool soft)
    {
        (_solid, _soft) = (solid, soft);
        Set(_metres, letGo: true);
    }

    /// <summary>Enter, or a click elsewhere.</summary>
    private void Typed()
    {
        if (int.TryParse(_text.Text, out int metres) && metres != _metres)
            Set(metres, letGo: true);
        else
            Draw();
    }

    private void Set(int metres, bool letGo)
    {
        _metres = Math.Clamp(metres, ClearSettings.MinDistance, ClearSettings.MaxDistance);
        Draw();
        RangePreview.ViewDistance(_metres, _solid, _soft, letGo);
    }

    private void Draw()
    {
        _text.Text = _metres.ToString();
        _fill.Width = TrackWidth * FloraPanel.PlaceOf(_metres);
        FloraPanel.Mark(_solidButton, _solid && !_soft);
        FloraPanel.Mark(_softButton, !_solid);
        FloraPanel.Mark(_bothButton, _solid && _soft);
    }
}

/// <summary>Esc closes it (the game's own closing key), and nothing below it gets keys or mouse.</summary>
public sealed class TopViewModel : ScreenViewModel
{
    internal int Distance { get; }
    internal bool Solid { get; }
    internal bool Soft { get; }
    internal Action? Finish;   // a typed number counts without Enter too

    internal TopViewModel(int distance, bool solid, bool soft)
    {
        Distance = distance;
        (Solid, Soft) = (solid, soft);
        AllowsInputBelowUI = false;
        AllowsInputFromLowerScreens = false;
        InitializeInputContext();
    }

    protected override void OnCloseRequested()
    {
        Finish?.Invoke();
        TopView.Leave("Esc was pressed");
    }
}
