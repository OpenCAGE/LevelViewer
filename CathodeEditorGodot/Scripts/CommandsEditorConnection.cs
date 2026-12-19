using CATHODE;
using CATHODE.Scripting;
using CATHODE.Scripting.Internal;
using Godot;
using Newtonsoft.Json;
using OpenCAGE.UnityConnection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public partial class CommandsEditorConnection : Node3D
{
    private const int DefaultWebSocketPort = 1702;

    private ClientWebSocket _client;
    private AlienScene _scene;
    //Sibling nodes in main.tscn. The paths are NodePaths made once rather than literals: a literal is a
    //temporary whose native handle the binding gives the engine with nothing keeping it alive (see
    //LevelViewerPick). The camera itself is cached too - FindCamera runs on every selection sync.
    private static readonly NodePath SiblingScenePath = new NodePath("../AlienScene");
    private static readonly NodePath SiblingCameraPath = new NodePath("../Camera3D");
    private Camera3D _camera;
    private CancellationTokenSource _connectionCts;
    private readonly int _webSocketPort = ResolveWebSocketPort();

    private readonly object _lock = new object();
    private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

    private string _levelName = "";
    private string _pathToAI = "";

    private List<uint> _pathComposites;
    private List<uint> _pathEntities;
    private bool _compositeLoaded;
    private bool _entitySelected;
    private uint _currentComposite;
    private uint _currentEntity;

    /* Everything selected in _currentComposite, _currentEntity first, when several entities are
       selected at once; empty for an ordinary one-entity selection. Ids only: they all share the
       selected entity's path, so each is that path with its own id on the end. */
    private List<uint> _selectionEntities = new List<uint>();

    /* Instance paths that ride along with the selection for marking only - a TriggerSequence's
       members. Kept apart from _selectionEntities: those are what the gizmo moves and what Delete
       deletes, and a sequence's members are neither. */
    private List<List<uint>> _selectionEntityPaths = null;

    /* Entity ids behind the gizmo's targets, in the gizmo's own order, so a drag knows which entity
       each moved node belongs to. */
    private List<uint> _gizmoTargetEntityIds = new List<uint>();

    /* Whether OpenCAGE's entity clipboard has anything on it, as it last said. Null until it says - an
       OpenCAGE from before ENTITY_CLIPBOARD_CHANGED never does - and the context menu's Paste then stays
       available, as Ctrl+V always is. */
    private bool? _entityClipboardHasContent;

    /* OpenCAGE's context menu for this viewport (issue 704): asked for by a right click here, drawn over
       there. While it is up, this window's next click or key is for closing it and nothing else. Up means
       OpenCAGE has said so (VIEWPORT_ACTION ContextMenuOpened) - or was asked so recently that its answer
       may still be on its way, since a menu takes a moment to open and a click can't be allowed to slip
       in under it. An OpenCAGE from before the menu never answers, and the asking then lapses. */
    private bool _editorContextMenuOpen;
    private ulong _editorContextMenuRequestedMsec;
    private const ulong EditorContextMenuPendingMsec = 500;

    private uint _currentEntityGOID = 0;

    private bool _didLoadLevel = true;
    private bool _levelReloadForced;
    //The scene a newly connected viewer's load builds (Packet.level_scene_root): 0 is the level's root
    private uint _levelLoadSceneRoot;

    private struct ParameterSyncKey : IEquatable<ParameterSyncKey>
    {
        public uint CompositeId;
        public uint EntityId;
        public uint ParameterName;

        public bool Equals(ParameterSyncKey other)
        {
            return CompositeId == other.CompositeId
                && EntityId == other.EntityId
                && ParameterName == other.ParameterName;
        }

        public override bool Equals(object obj)
        {
            return obj is ParameterSyncKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)CompositeId;
                hash = (hash * 397) ^ (int)EntityId;
                hash = (hash * 397) ^ (int)ParameterName;
                return hash;
            }
        }
    }

    private class PendingParameterSync
    {
        public ShortGuid DataCompositeID;
        public ShortGuid DataEntityID;
        public ShortGuid VisualCompositeID;
        public ShortGuid VisualEntityID;
        public SyncedParameter Sync;
        public bool FromPointer;
        public bool PointedOverride;
        public Node3D VisualLimitNode;
    }

    private readonly Dictionary<ParameterSyncKey, PendingParameterSync> _pendingParameterSyncs = new Dictionary<ParameterSyncKey, PendingParameterSync>();
    private readonly ConcurrentQueue<string> _incomingMessages = new ConcurrentQueue<string>();

    /* Entity adds and removals, in the order they arrived. One queue, not one slot and not two queues:
       a whole message batch is drained before this is consumed, so a multi-entity add (a multi-selection
       duplicate, a multi-entity viewport paste) needs a queue, and a removal and an add of the SAME id in
       one batch - a proxy re-pointed in OpenCAGE arrives as ENTITY_DELETED then ENTITY_ADDED - has to be
       applied as sent, or the add spawns a second node and the removal then takes one of the pair. */
    private struct EntityOp
    {
        public bool Add;
        //A whole composite deleted: in the same queue as the entity adds and removals, so all of them happen in packet order
        public bool RemoveComposite;
        public ShortGuid Composite;
        public ShortGuid Entity;
    }
    private readonly Queue<EntityOp> _entityOps = new Queue<EntityOp>();

    /* Inside a scene batch (an import) the script copy is kept up to date and the scene is left alone:
       the COMPOSITE_RELOADED the batch ends with rebuilds it whole. Should the batch end without one,
       the scene is rebuilt then, so nothing deleted or added in it is ever shown stale. */
    private int _sceneBatchDepth;
    private bool _sceneBatchTouched;
    private bool _sceneBatchRebuildQueued;
    private bool InSceneBatch => _sceneBatchDepth > 0;

    /* A batch whose end was never seen (the socket dropped in it) would leave the scene never touched again. Call under _lock. */
    private void ResetSceneBatch(string why)
    {
        if (_sceneBatchDepth != 0)
            ViewerLog.Print("Scene batch left open (" + why + "): closed");
        _sceneBatchDepth = 0;
        _sceneBatchTouched = false;
        _sceneBatchRebuildQueued = false;
    }

	public bool ShowCameraPosition => _showCameraPosition;
	public bool FocusOnSelected => _focusOnSelected;
	public bool FixCameraToSelected => _fixCameraToSelected;
	private bool _showCameraPosition = true;
	private bool _focusOnSelected = false;
	private bool _fixCameraToSelected = false;
    private bool _hideNestedScriptEntities = false;

    /* Live link camera sync (the stream_camera_pose setting): while OpenCAGE has it on, the camera sends where it is
       as VIEWER_CAMERA_POSE (LevelViewerCamera.SendCameraPoseIfMoved). Written from the settings a packet carries, read
       by the camera every frame: volatile rather than under _lock, which that read would otherwise take every frame. */
    private volatile bool _streamCameraPose = false;
    public bool IsStreamingCameraPose => _streamCameraPose;

    /* The newest camera pose not yet handed to the socket, and whether a send of one is under way. Poses go one at a
       time, the newest each time. Sent as they came, a socket slow to drain (OpenCAGE busy) would queue them all on
       _sendLock, which does not keep order: an older pose could land after the one the camera stopped on, and leave
       the game looking from there. */
    private readonly object _cameraPoseLock = new object();
    private Packet _pendingCameraPose;
    private bool _cameraPoseSendRunning;

    /* LiveLink Camera "Sync game camera to viewport" (the camera_follows_game setting): while OpenCAGE has it on, the
       camera follows the game's (LevelViewerCamera.IsFollowingGameCamera), which comes as VIEWPORT_SET_CAMERA. Written
       from the settings a packet carries, like _streamCameraPose; each change reaches the camera a deferred call later,
       in the order they came, so every switch-on is answered. */
    private volatile bool _cameraFollowsGame = false;

    /* The newest VIEWPORT_SET_CAMERA not yet put on the camera while it follows the game, and whether a call to put it
       there is queued. They come about 30 a second, and several can be handled in one go: only the newest is worth
       anything, so it is the one applied, once, when the deferred call runs. */
    private readonly object _followedCameraPoseLock = new object();
    private Packet _pendingFollowedCameraPose;
    private bool _followedCameraPoseApplyQueued;

    private bool _renderFiltersDirty = false;
    private bool _nestedVisibilityDirty = false;
    private uint _nestedVisibilityPreviousCompositeId = 0;
    private int _renderFiltersGeneration = 0;
    private HashSet<uint> _renderFiltersChangedFunctionTypes = null;

    /// <summary>Composite path depth last seen from OpenCAGE packets (detect editor navigating back).</summary>
    private int _syncedCompositePathDepth;

    private LevelViewerTransformGizmo _transformGizmo;
    public LevelViewerTransformGizmo TransformGizmo => _transformGizmo;

    /// <summary>Entity creation mode: FunctionType (uint) placed on viewport click, 0 = off.</summary>
    private uint _createFunctionType;
    private static Texture2D _penCursorTexture;
    public bool CreateModeActive => _createFunctionType != 0;

    /* Measuring (the measure_mode setting, the toolbar's Measure): a left click puts down a point of the camera's ruler
       (LevelViewerMeasure) instead of selecting. Written from the settings a packet carries, read by the camera's input
       on the main thread: volatile, like _streamCameraPose. */
    private volatile bool _measureMode;
    public bool MeasureModeActive => _measureMode;

    /// <summary>Block resync echo from our own outbound transform packets.</summary>
    private bool _suppressParameterResync;
    private bool _compositeFocusDirty;
    private bool _compositeFocusRefreshScheduled;
    private bool _forceSelectionApply;
    /// <summary>Where the selection waiting in _pathEntities came from; consumed by ApplySelectionNow.</summary>
    private AlienScene.SelectionOrigin _pendingSelectionOrigin = AlienScene.SelectionOrigin.Remote;
    private readonly HashSet<uint> _viewerOriginatedEntityAdds = new HashSet<uint>();
    private bool _antialiasApplied;
    //As the packets last asked (applied on the main thread a moment after)
    private LevelViewerDrawDistance _drawDistance = LevelViewerViewportDefinitions.DefaultDrawDistance;
    /* The links out of entities taken out of the script's copy, by composite and entity, until they come back. Links aren't
       part of the entity sync, and OpenCAGE resends a changed entity as removed and added again (and an undone delete brings
       it back the same way): added from its record alone it lost them, and with them whatever is wired into its pins - a
       FogSetting's distance and density, fed from constants. Under _lock; emptied when a level loads. */
    private readonly Dictionary<(uint composite, uint entity), List<EntityConnector>> _linksOfRemoved = new Dictionary<(uint composite, uint entity), List<EntityConnector>>();
    private readonly HashSet<uint> _releasedEphemeralAliases = new HashSet<uint>();
    private uint _progressiveDeepSelectLeafId;
    private int _progressiveDeepSelectDepth;
    private uint _progressiveDeepSelectActiveComposite;
    private uint[] _progressiveDeepSelectInstancePath = System.Array.Empty<uint>();
    private List<uint> _progressiveDeepSelectEntityIds;
    private List<uint> _progressiveDeepSelectCompositeIds;
    /* Aliases a deep-select pick made and nothing has used yet. Ctrl-clicking several nested entities
       makes one each, so these are sets: an alias is let go when it leaves the selection, not when
       the selection merely moves on to another one. */
    private readonly List<(uint Composite, uint Entity)> _ephemeralDeepSelectAliases = new List<(uint, uint)>();
    private readonly List<(uint Composite, uint Entity)> _pendingEphemeralDeepSelectReleases = new List<(uint, uint)>();

    public bool IsWebSocketConnected => _client != null && _client.State == WebSocketState.Open;

    //OpenCAGE launches (and owns) this process, so once it's gone there's nothing for us to do. Without this
    //the reconnect loop would retry forever and leave an orphaned viewer running in the background whenever
    //OpenCAGE is force-closed. Ports are per-instance, so this only ever reacts to our own editor going away.
    private const double EditorLostShutdownSeconds = 30.0;

    /// <summary>How long the polite shutdown gets before the process is taken down by force.</summary>
    private const int HardExitGraceMilliseconds = 5000;

    /// <summary>
    /// When the editor was last known to be there, as UTC ticks. Starts at process start, so a viewer
    /// that never manages to connect at all still times out rather than retrying forever.
    /// </summary>
    private long _lastConnectedTicks;

    private volatile bool _shutdownRequested;
    private Thread _watchdogThread;

    public override void _Ready()
    {
        ViewerLog.InstallGlobalExceptionHandlers();
        LevelViewerEmbeddedFocus.ConfigureEmbeddedStartup();
        ViewerLog.Print("Level Viewer starting. Viewer log: " + (ViewerLog.LogFilePath ?? "<unavailable>"));
        AlienSceneMaterials.LimitSamplersOnAppleGpu();
        _scene = GetNode<AlienScene>(SiblingScenePath);
        _connectionCts = new CancellationTokenSource();
        ViewerLogBridge.RegisterConnection(this);
        ViewerPopulateBridge.RegisterConnection(this);
        if (_scene != null)
        {
            _scene.OnSelectionChanged += OnSceneSelectionChanged;
            _scene.OnLoaded += OnScenePopulated;
        }
        Callable.From(EnsureTransformGizmo).CallDeferred();
        SetPhysicsProcess(false);
        Interlocked.Exchange(ref _lastConnectedTicks, DateTime.UtcNow.Ticks);
        StartEditorWatchdog();
        GetTree().Root.FilesDropped += OnViewportFilesDropped;
        _ = ReconnectLoopAsync(_connectionCts.Token);
    }

    /// <summary>
    /// Watches for the editor going away, on a thread of its own.
    ///
    /// Deliberately not part of the reconnect loop. That loop is async, so every await resumes on
    /// Godot's synchronisation context - the main thread - which means it only makes progress while the
    /// main loop is turning. The situation this guard exists for is exactly the one where that can't be
    /// relied on: the viewer's stdout is a pipe owned by OpenCAGE and its window is a child of an
    /// OpenCAGE window, so an editor that dies badly can leave the main loop wedged and the timeout
    /// never reached.
    /// </summary>
    private void StartEditorWatchdog()
    {
        _watchdogThread = new Thread(EditorWatchdogLoop)
        {
            Name = "OpenCAGE editor watchdog",
            IsBackground = true,
        };
        _watchdogThread.Start();
    }

    private void EditorWatchdogLoop()
    {
        while (!_shutdownRequested)
        {
            Thread.Sleep(1000);

            CancellationTokenSource cts = _connectionCts;
            if (cts == null || cts.IsCancellationRequested)
                return;

            //Socket state, not loop progress: a long level load blocks the main thread for a while, and
            //that must not read as a lost editor while the connection is still up
            if (IsWebSocketConnectedSafe())
            {
                Interlocked.Exchange(ref _lastConnectedTicks, DateTime.UtcNow.Ticks);
                continue;
            }

            DateTime lastConnected = new DateTime(Interlocked.Read(ref _lastConnectedTicks), DateTimeKind.Utc);
            if ((DateTime.UtcNow - lastConnected).TotalSeconds < EditorLostShutdownSeconds)
                continue;

            RequestEditorLostShutdown("no Commands Editor for " + EditorLostShutdownSeconds + "s");
            return;
        }
    }

    private bool IsWebSocketConnectedSafe()
    {
        try
        {
            ClientWebSocket client = _client;
            return client != null && client.State == WebSocketState.Open;
        }
        catch
        {
            //Raced with the reconnect loop disposing and replacing it
            return false;
        }
    }

    public void EnsureTransformGizmo()
    {
        if (_transformGizmo != null && GodotObject.IsInstanceValid(_transformGizmo))
            return;

        _transformGizmo = new LevelViewerTransformGizmo();
        _transformGizmo.Name = "TransformGizmo";
        _transformGizmo.OnTransformChanged = OnGizmoTransformChanged;
        _transformGizmo.OnTransformPreview = OnGizmoTransformPreview;
        _transformGizmo.OnTransformPreviewEnded = OnGizmoTransformPreviewEnded;
        _transformGizmo.OnDragCommitted = OnGizmoDragCommitted;
        _transformGizmo.OnDuplicateRequested = SendEntityDuplicateRequest;
        _transformGizmo.OnCloneCancelled = SendGestureCancelRequest;
        _transformGizmo.VertexSnapProvider = ProvideNearestVertex;
        GetTree().CurrentScene?.AddChild(_transformGizmo);

        SplineEdit.RetargetGizmo = () => SyncTransformGizmoToSelection();
        SplineEdit.IsGizmoDragging = () => _transformGizmo != null && GodotObject.IsInstanceValid(_transformGizmo) && _transformGizmo.IsDragging;
    }

    /// <summary>The spline editor's Edit in Viewport mode (SPLINE_EDIT): its handles, and the point the gizmo moves.</summary>
    public LevelViewerSplineEdit SplineEdit { get; } = new LevelViewerSplineEdit();
    public bool SplineEditActive => SplineEdit.Active;

    /* A left click while editing a spline: the point whose handle it landed on becomes the editor's selected point. The
       editor owns the working copy, so it is asked rather than told, and answers with the whole spline. False when the
       click was not on another point's handle, for the gizmo to have. */
    public bool SplineEditClickAt(Camera3D camera, Vector2 screenPosition)
    {
        if (!SplineEdit.TryPick(camera, screenPosition, out int index))
            return false;
        SendMessage(new Packet(PacketEvent.SPLINE_EDIT_POINT_PICKED)
        {
            spline_edit_entity = SplineEdit.EntityId,
            spline_edit_selected = index,
        });
        return true;
    }

    /// <summary>Resize handles on the selected brush (BRUSH_EDIT).</summary>
    public LevelViewerBrushHandles BrushHandles { get; } = new LevelViewerBrushHandles();
    public bool BrushHandlesActive => BrushHandles.Active;

    /* A left press on a brush's face handle starts dragging that face. False when the press was not on one, for the gizmo. */
    public bool BrushHandleMouseDown(Camera3D camera, Vector2 screenPosition)
    {
        if (!BrushHandles.Active)
            return false;
        //A mesh brush: its vertex handles
        if (BrushHandles.IsMesh)
        {
            if (!BrushHandles.TryPickVertex(camera, screenPosition, out int vertex))
                return false;
            BrushHandles.BeginVertexDrag(camera, vertex, screenPosition);
            LevelViewerRenderIdleThrottle.NotifyUserActivity();
            return true;
        }
        if (!BrushHandles.TryPick(camera, screenPosition, out int face))
            return false;
        BrushHandles.BeginDrag(camera, face, screenPosition);
        LevelViewerRenderIdleThrottle.NotifyUserActivity();
        return true;
    }

    public bool BrushHandleMouseMove(Camera3D camera, Vector2 screenPosition)
    {
        if (!BrushHandles.Dragging)
            return false;
        BrushHandles.DragTo(camera, screenPosition);
        LevelViewerRenderIdleThrottle.NotifyUserActivity();
        return true;
    }

    /* Let go of a face handle: the brush's new bounds go to the editor, which rebuilds it and sends the handles again */
    public bool BrushHandleMouseUp()
    {
        if (!BrushHandles.Dragging)
            return false;
        if (BrushHandles.DraggingVertex)
        {
            if (BrushHandles.EndVertexDrag(out int vertex, out float[] vertices))
            {
                SendMessage(new Packet(PacketEvent.BRUSH_EDIT_VERTICES)
                {
                    brush_edit_entity = BrushHandles.EntityId,
                    brush_edit_vertex = vertex,
                    brush_edit_vertices = vertices,
                });
            }
            return true;
        }
        if (BrushHandles.EndDrag(out int face, out Vector3 min, out Vector3 max))
        {
            SendMessage(new Packet(PacketEvent.BRUSH_EDIT_RESIZED)
            {
                brush_edit_entity = BrushHandles.EntityId,
                brush_edit_face = face,
                brush_edit_min = new float[] { min.X, min.Y, min.Z },
                brush_edit_max = new float[] { max.X, max.Y, max.Z },
            });
        }
        return true;
    }

    /// <summary>Delete while editing a spline: the selected point goes, not the SplinePath. False if there is none.</summary>
    public bool RequestSplineEditPointDelete()
    {
        if (!SplineEdit.Active || SplineEdit.Selected < 0)
            return false;
        SendMessage(new Packet(PacketEvent.SPLINE_EDIT_POINT_DELETE_REQUEST)
        {
            spline_edit_entity = SplineEdit.EntityId,
            spline_edit_selected = SplineEdit.Selected,
        });
        return true;
    }

    /// <summary>Escape while editing a spline: ask the editor to leave Edit in Viewport. False if it isn't on.</summary>
    public bool RequestSplineEditExit()
    {
        if (!SplineEdit.Active)
            return false;
        SendMessage(new Packet(PacketEvent.SPLINE_EDIT_EXIT_REQUEST) { spline_edit_entity = SplineEdit.EntityId });
        return true;
    }

    private Camera3D FindCamera()
    {
        if (_camera != null && GodotObject.IsInstanceValid(_camera))
            return _camera;

        // Node is named "Camera3D" in the main scene (see main.tscn).
        _camera = GetNodeOrNull<Camera3D>(SiblingCameraPath)
            ?? GetTree()?.Root?.FindChild("Camera3D", true, false) as Camera3D;
        return _camera;
    }

    private void OnSceneSelectionChanged(Node3D selectedNode, AlienScene.SelectionOrigin origin)
    {
        Callable.From(() =>
        {
            SyncTransformGizmoToSelection();
            ApplyCameraSelectionBehavior(selectedNode, origin);
        }).CallDeferred();
    }

    /* A populate takes the selection off with the scene it frees. Building the composite on screen again (a scene
       batch's rebuild, an add too big to spawn one at a time, the view put back after the save's previews) leaves
       OpenCAGE's selection as it was, so nothing more is sent - and the apply skipped it as the entity already shown:
       the inspector kept the entity with nothing marked on screen and no gizmo. The selection held here goes back on
       the new scene. Only while an entity is selected; one already on its way keeps its own origin. */
    private void OnScenePopulated()
    {
        lock (_lock)
        {
            if (!_entitySelected)
                return;
            if (!_forceSelectionApply && _currentEntityGOID == _currentEntity)
                _pendingSelectionOrigin = AlienScene.SelectionOrigin.Restore;
            _forceSelectionApply = true;
        }
        WakePhysicsProcess();
    }

    /// <summary>
    /// "Focus on selected" reframes the camera for a selection that arrives from OpenCAGE. A viewport
    /// pick is left alone - the user is already looking at what they clicked - though "fix camera to
    /// selected" still starts following it from where the camera is; so is a selection put back after a
    /// rebuild, which is nothing new to look at. Either way the thing framed or
    /// followed is what <see cref="AlienScene.TryResolveFocusTarget"/> says. A remote selection always
    /// moves the camera to the thing; what varies is whether its bounds are fitted or the camera just
    /// goes and stands at it, because fitting the environment instance fits the whole level (issue 634).
    /// </summary>
    private void ApplyCameraSelectionBehavior(Node3D selectedNode, AlienScene.SelectionOrigin origin)
    {
        LevelViewerCamera camera = FindCamera() as LevelViewerCamera;
        if (camera == null)
            return;

        //Mid drag - including a shift-clone's copies being selected in and handed the drag, even one let go
        //before they came - the user is already looking at what they are moving; do not fly the camera off to it.
        if (_transformGizmo != null && GodotObject.IsInstanceValid(_transformGizmo)
            && (_transformGizmo.IsDragging || _transformGizmo.IsHandoverArmed || _transformGizmo.TookHandover))
            return;

        if (selectedNode == null || !GodotObject.IsInstanceValid(selectedNode) || !_focusOnSelected || _scene == null
            || !_scene.TryResolveFocusTarget(selectedNode, camera.FocusMaxDistance, out Node3D target, out bool framePositionOnly))
        {
            camera.ClearSelectionFollow();
            return;
        }

        if (origin == AlienScene.SelectionOrigin.ViewportPick || origin == AlienScene.SelectionOrigin.Restore)
        {
            if (_fixCameraToSelected)
                camera.FollowSelectionWithoutFraming(target);
            else
                camera.ClearSelectionFollow();
            return;
        }

        camera.HandleSelectionFocus(target, _fixCameraToSelected, framePositionOnly);
    }

    private void ApplyCameraSettingsFollowState()
    {
        LevelViewerCamera camera = FindCamera() as LevelViewerCamera;
        if (camera == null)
            return;

        if (!_fixCameraToSelected || !_focusOnSelected)
        {
            camera.ClearSelectionFollow();
            return;
        }

        if (_scene != null && _scene.TryGetSelectedEntity(out Node3D selected)
            && _scene.TryResolveFocusTarget(selected, camera.FocusMaxDistance, out Node3D target, out bool framePositionOnly))
            camera.HandleSelectionFocus(target, fixCamera: true, framePositionOnly: framePositionOnly);
        else
            camera.ClearSelectionFollow();
    }

    public void SyncTransformGizmoToSelection(Camera3D camera = null)
    {
        if (_transformGizmo == null || !GodotObject.IsInstanceValid(_transformGizmo))
            EnsureTransformGizmo();

        if (_transformGizmo == null)
            return;

        //Creation mode disables the transform gizmo entirely
        if (CreateModeActive)
        {
            _transformGizmo.ClearTarget();
            return;
        }

        //Editing a spline in the viewport: the gizmo moves its selected point, never the entity
        if (SplineEdit.Active)
        {
            _gizmoTargetEntityIds = new List<uint>();
            Node3D point = SplineEdit.GizmoTarget;
            if (point != null)
                _transformGizmo.SetTarget(point, camera ?? FindCamera());
            else
                _transformGizmo.ClearTarget();
            return;
        }

        Camera3D activeCamera = camera ?? FindCamera();
        List<Node3D> targets = new List<Node3D>();
        List<uint> targetEntityIds = new List<uint>();
        if (_scene != null)
        {
            _scene.GetSelectedEntities(targets, targetEntityIds);

            //Only what can actually be moved; the first survivor anchors the gizmo
            for (int i = targets.Count - 1; i >= 0; i--)
            {
                if (_scene.SupportsTransformGizmo(targets[i]))
                    continue;

                targets.RemoveAt(i);
                targetEntityIds.RemoveAt(i);
            }
        }

        _gizmoTargetEntityIds = targetEntityIds;
        if (targets.Count > 0)
            _transformGizmo.SetTargets(targets, activeCamera);
        else
            _transformGizmo.ClearTarget();
    }

    public override void _ExitTree()
    {
        ViewerLogBridge.ClearConnection();
        ViewerPopulateBridge.ClearConnection();
        _connectionCts?.Cancel();
        _connectionCts?.Dispose();
        _connectionCts = null;

        if (_scene != null)
        {
            _scene.OnSelectionChanged -= OnSceneSelectionChanged;
            _scene.OnLoaded -= OnScenePopulated;
        }

        if (_scene == null)
            return;

        PreviewVisualUtility.CleanupAllFunctionEntityPreviews(_scene);

        if (_scene.ParentNode != null && GodotObject.IsInstanceValid(_scene.ParentNode))
            _scene.ParentNode.QueueFree();

        base._ExitTree();
    }

    public override void _Process(double delta)
    {
        if (LevelViewerRenderIdleThrottle.IsSuspended)
        {
            Callable.From(() => SetProcess(false)).CallDeferred();
            return;
        }

        // Never let a per-frame exception (e.g. a stale/disposed node reference surfacing as
        // ObjectDisposedException) escape the engine callback and tear down the process.
        try
        {
            FlushPendingParameterSyncs();
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] _Process failed: " + ex);
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton or InputEventMouseMotion or InputEventKey)
        {
            if (!IsProcessing())
                SetProcess(true);
            LevelViewerRenderIdleThrottle.NotifyUserActivity();
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        try
        {
            PhysicsProcessInternal();
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] PhysicsProcess failed: " + ex);
        }
        finally
        {
            if (!HasPendingPhysicsWork())
                SetPhysicsProcess(false);
        }
    }

    private void WakePhysicsProcess()
    {
        // Called from the WebSocket receive thread as well as the main thread. IsPhysicsProcessing()
        // and SetPhysicsProcess() touch Node internals and must only run on the main thread, so the
        // whole check is marshalled there (accessing them off-thread can hard-crash the process).
        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(this) && !IsPhysicsProcessing())
                SetPhysicsProcess(true);
        }).CallDeferred();
    }

    private bool HasPendingPhysicsWork()
    {
        if (!_incomingMessages.IsEmpty)
            return true;
        if (_levelName != "" && _didLoadLevel)
            return true;
        if (_entityOps.Count > 0)
            return true;
        if (_forceSelectionApply || _currentEntityGOID != _currentEntity)
            return true;

        lock (_lock)
        {
            if (_renderFiltersDirty || _compositeFocusDirty || _zonesDirty)
                return true;
        }

        return false;
    }

    private void PhysicsProcessInternal()
    {

        if (LevelViewerRenderIdleThrottle.IsSuspended && _incomingMessages.IsEmpty)
            return;

        // A resource snapshot being taken in holds everything behind it: what follows (an entity resource
        // naming a model the snapshot brought) has to see the tables it describes.
        while (!(_scene?.IsResourceSyncBusy ?? false) && _incomingMessages.TryDequeue(out string message))
            HandleMessage(message);

        if (_levelName != "" && _didLoadLevel)
        {
            string level = _levelName;
            string pathToAi = _pathToAI;
            _didLoadLevel = false;
            bool forced = _levelReloadForced;
            _levelReloadForced = false;
            uint sceneRoot = _levelLoadSceneRoot;
            _levelLoadSceneRoot = 0;

            if (forced || !ShouldSkipLevelReload(level, pathToAi))
                Callable.From(() =>
                {
                    if (forced)
                        _scene.SetSceneRootForLevelLoad(new ShortGuid(sceneRoot));
                    lock (_lock)
                        _linksOfRemoved.Clear();
                    _scene.QueueLoadLevel(level, pathToAi);
                }).CallDeferred();
        }

        if (_entityOps.Count > 0)
        {
            //One line for a batch of adds (a whole composite's contents) or of removals (a box's worth of
            //deep-select aliases let go of), not one per entity
            int adds = 0, removals = 0;
            foreach (EntityOp op in _entityOps)
            {
                if (op.Add) adds++;
                else if (!op.RemoveComposite) removals++;
            }

            /* Every op here is already in the script's copy (the packets are read into it as they arrive), so when the adds
               would put back a large share of the scene one entity at a time, building the composite on screen again from
               that copy gets to the same place about three times sooner (see IsIncrementalSpawnTooBig). */
            if (adds > 0 && _scene.IsIncrementalSpawnTooBig(_entityOps.Where(o => o.Add).Select(o => (o.Composite, o.Entity)).ToList()))
            {
                ViewerLog.Print("Rebuilding the composite on screen rather than spawning " + adds + " entities (and removing " + removals + ") one at a time");
                _entityOps.Clear();
                _scene.RebuildLoadedComposite();
                adds = removals = 0;
            }

            if (adds > 1)
                ViewerLog.Print("Adding " + adds + " entities");
            if (removals > 1)
                ViewerLog.Print("Removing " + removals + " entities");
            //The highlights are rebuilt once for the whole batch, as for adds: once per removal it was 0.4 s each on Torrens
            bool removedAny = false;
            System.Diagnostics.Stopwatch batchTime = System.Diagnostics.Stopwatch.StartNew();
            bool focusReleased = false;
            while (_entityOps.Count > 0)
            {
                EntityOp op = _entityOps.Dequeue();
                LevelViewerSentMessages.PumpIfDue();
                /* A batch that runs on keeps this thread from OpenCAGE's focus changes as a populate does, and OpenCAGE froze
                   on one until it was done: hand focus back to it, as a populate does before it starts - once the batch
                   has run a while, or before an add that brings a composite instance (one op, and it can be a whole level). */
                if (!focusReleased && (batchTime.ElapsedMilliseconds > 250 || (op.Add && _scene.IsCompositeInstanceEntity(op.Composite, op.Entity))))
                {
                    focusReleased = true;
                    try
                    {
                        LevelViewerEmbeddedFocus.ReleaseFocusToHostUnlessDragging();
                    }
                    catch (Exception e)
                    {
                        ViewerLog.PrintErr("[Focus] Could not hand focus back during a long entity batch: " + e.Message);
                    }
                }
                if (op.RemoveComposite)
                {
                    /* In packet order: drained after every add and removal of the tick instead, an undo then redo of Create
                       Composite Variant (or of a refactor) handled together freed the placement the redo had just put back -
                       it was registered under the composite by then - and it stayed gone until the next populate */
                    ViewerLog.Print("Removing composite: " + op.Composite.AsUInt32);
                    _scene.RemoveComposite(op.Composite);
                    removedAny = true;
                }
                else if (op.Add)
                {
                    if (adds == 1)
                        ViewerLog.Print("Adding entity: " + op.Entity.AsUInt32);
                    /* One that fails is reported and the batch goes on: thrown out of here, it skipped the rest of the batch's
                       ending too - the highlight refresh below, so what had been added stayed out of its zone colour */
                    try
                    {
                        _scene.AddEntity(op.Composite, op.Entity);
                    }
                    catch (Exception e)
                    {
                        ViewerLog.PrintErr("[Viewer] Adding entity " + op.Entity.AsUInt32 + " to " + op.Composite.AsUInt32 + " failed: " + e);
                    }
                }
                else
                {
                    if (removals == 1)
                        ViewerLog.Print("Removing entity: " + op.Entity.AsUInt32);
                    removedAny |= _scene.RemoveEntity(op.Composite, op.Entity, refreshHighlights: false, logEach: removals == 1);
                }
            }
            if (adds > 0 || removedAny)
                _scene.RefreshEntityHighlights();
            //The level's fog and planets read their values from the script's entities, some of which just came or went
            LevelViewerFog.Rescan(_scene);
            PlanetLook.RequestRefresh(_scene);
            //Worth a line when it is long enough for OpenCAGE to have noticed: this is the viewer's busiest path outside a populate
            if (batchTime.ElapsedMilliseconds > 1000)
                ViewerLog.Print("Entity batch (" + adds + " added, " + removals + " removed) took " + (batchTime.ElapsedMilliseconds / 1000.0).ToString("0.0") + " s");
        }

        bool sceneFiltersDirty = false;
        lock (_lock)
        {
            sceneFiltersDirty = _sceneFiltersDirty;
            _sceneFiltersDirty = false;
        }

        bool stateInfoDirty = false;
        int navMeshState = -1;
        int coverState = -1;
        lock (_lock)
        {
            stateInfoDirty = _stateInfoDirty;
            _stateInfoDirty = false;
            navMeshState = _pendingNavMeshState;
            coverState = _pendingCoverState;
        }

        if (stateInfoDirty && _scene != null && _scene.Content.Loaded)
            _scene.ApplyStateInfoOverlays(navMeshState, coverState);

        if (sceneFiltersDirty && _scene != null && _scene.Content.Loaded)
            _scene.RefreshSceneGeometryFilters();

        bool zonesDirty = false;
        lock (_lock)
        {
            zonesDirty = _zonesDirty;
            _zonesDirty = false;
        }

        if (zonesDirty && _scene != null && _scene.Content.Loaded)
            _scene.RefreshZoneOverlay();

        int renderFiltersGeneration = -1;
        lock (_lock)
        {
            if (_renderFiltersDirty)
                renderFiltersGeneration = _renderFiltersGeneration;
        }

        if (renderFiltersGeneration >= 0)
        {
            bool nestedVisibilityDirty = false;
            uint nestedVisibilityPreviousCompositeId = 0;
            HashSet<uint> changedFunctionTypes = null;
            lock (_lock)
            {
                nestedVisibilityDirty = _nestedVisibilityDirty;
                nestedVisibilityPreviousCompositeId = _nestedVisibilityPreviousCompositeId;
                _nestedVisibilityDirty = false;

                changedFunctionTypes = _renderFiltersChangedFunctionTypes;
                _renderFiltersChangedFunctionTypes = null;
            }

            /* A refresh that threw used to leave the dirty flag set: it ran again (in full - the changed set was already
               taken) every physics tick for good, and the selection and focus below were never reached, so the viewport
               stopped following the editor. Logged once and let go instead; the next filter change refreshes again. */
            try
            {
                if (nestedVisibilityDirty)
                {
                    _scene.RefreshNestedCompositeVisibility(
                        nestedVisibilityPreviousCompositeId,
                        PreviewVisibilitySettings.ActiveCompositeId);
                }
                else
                {
                    _scene.RefreshRenderFilters(changedFunctionTypes);
                }

                SyncTransformGizmoToSelection();
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("[Viewer] Render filter refresh failed: " + ex);
            }

            lock (_lock)
            {
                if (_renderFiltersGeneration == renderFiltersGeneration)
                    _renderFiltersDirty = false;
            }
        }

        bool compositeFocusDirty = false;
        lock (_lock)
        {
            compositeFocusDirty = _compositeFocusDirty;
        }

        if (_forceSelectionApply || _currentEntityGOID != _currentEntity)
            ApplySelectionNow();

        if (compositeFocusDirty && _scene != null && _scene.Content.Loaded && !_compositeFocusRefreshScheduled)
        {
            _compositeFocusRefreshScheduled = true;
            int contentGeneration = _scene.ContentGeneration;
            Callable.From(() =>
            {
                try
                {
                    if (_scene != null
                        && GodotObject.IsInstanceValid(_scene)
                        && _scene.Content.Loaded
                        && _scene.ContentGeneration == contentGeneration)
                    {
                        _scene.RefreshCompositeFocus();
                    }
                }
                catch (Exception ex)
                {
                    ViewerLog.PrintErr("[Viewer] Composite focus refresh failed: " + ex);
                }
                finally
                {
                    lock (_lock)
                    {
                        _compositeFocusDirty = false;
                        _compositeFocusRefreshScheduled = false;
                    }
                }
            }).CallDeferred();
        }
    }

    private bool ShouldSkipLevelReload(string levelName, string pathToAi)
    {
        if (_scene?.Content?.Loaded != true || string.IsNullOrEmpty(levelName))
            return false;

        if (!string.Equals(_pathToAI, pathToAi, StringComparison.OrdinalIgnoreCase))
            return false;

        string loadedName = _scene.Content.Level?.Name;
        return !string.IsNullOrEmpty(loadedName)
            && string.Equals(loadedName, levelName, StringComparison.OrdinalIgnoreCase);
    }

    //The version this viewer speaks, read once: making a whole Packet to ask it, for every packet received, made a dozen collections each time
    private static readonly int OurPacketVersion = new Packet().version;

    private void HandleMessage(string data)
    {
        Packet packet;
        try
        {
            packet = JsonConvert.DeserializeObject<Packet>(data);
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] HandleMessage deserialize failed: " + ex.Message
                + " | payloadLen=" + (data?.Length ?? 0));
            WebSocketPacketLog.LogReceiveFailed(data?.Length ?? 0, ex.Message);
            return;
        }

        if (packet == null)
        {
            ViewerLog.PrintErr("[Viewer] HandleMessage received null packet | payloadLen=" + (data?.Length ?? 0));
            WebSocketPacketLog.LogReceiveFailed(data?.Length ?? 0, "null packet");
            return;
        }

        WebSocketPacketLog.LogReceived(packet, data?.Length ?? 0);

        // Diagnostic breadcrumb (skip the high-frequency drag/param/camera spam) so viewer.log shows the
        // exact packet sequence leading up to a crash.
        if (packet.packet_event != PacketEvent.ENTITY_MOVED
            && packet.packet_event != PacketEvent.ENTITY_PARAMETER_MODIFIED
            && !WebSocketPacketLog.IsStreamed(packet))
            ViewerLog.Print("Packet: " + packet.packet_event);

        if (packet.version != OurPacketVersion)
        {
            ViewerLog.PrintErr("Your Commands Editor is utilising a different API version than this Godot client!!\nPlease ensure both are up to date.");
            return;
        }

        if (packet.entity_clipboard_has_content.HasValue)
        {
            lock (_lock)
                _entityClipboardHasContent = packet.entity_clipboard_has_content.Value;
        }

        //Nothing but the clipboard state, taken above: the selection it carries is only there for older viewers
        if (packet.packet_event == PacketEvent.ENTITY_CLIPBOARD_CHANGED)
            return;

        // OpenCAGE echoes ENTITY_ADDED with its current (pre-selection) drill path, which would clear our selection.
        if (packet.packet_event == PacketEvent.ENTITY_ADDED)
        {
            lock (_lock)
            {
                if (_viewerOriginatedEntityAdds.Remove(packet.entity))
                    return;
            }
        }

        /* Likewise the ENTITY_DELETED answering an alias this side released: it goes out while OpenCAGE's
         * inspector is still between that alias and whatever replaced it, so its path says nothing is
         * selected - which the general handling below would take as the replacement being abandoned too.
         * Take the removal, leave the selection alone. */
        if (packet.packet_event == PacketEvent.ENTITY_DELETED)
        {
            bool releasedHere;
            lock (_lock)
            {
                releasedHere = _releasedEphemeralAliases.Remove(packet.entity);
                //A set deleted together (batch_entities) is answered as one packet
                if (packet.batch_entities != null)
                {
                    for (int i = 0; i < packet.batch_entities.Count; i++)
                        releasedHere |= _releasedEphemeralAliases.Remove(packet.batch_entities[i]);
                }
            }
            if (releasedHere)
            {
                RemoveDeletedEntity(packet);
                return;
            }
        }

        if (packet.packet_event == PacketEvent.RENDER_FILTERS_CHANGED)
        {
            lock (_lock)
            {
                bool sceneFiltersChanged = RenderFilters.ApplySceneFiltersFromPacket(packet.scene_render_filters);
                if (packet.box_render_filters != null && RenderFilters.ApplyFromPacket(packet.box_render_filters, out HashSet<uint> changed))
                    MarkRenderFiltersDirty(changed);
                if (sceneFiltersChanged)
                    MarkSceneFiltersDirty();
            }
            return;
        }

        if (packet.packet_event == PacketEvent.MATERIAL_MAPPING_MODIFIED)
        {
            SyncedMaterialMappingSet mappingSync = packet.material_mapping;
            int contentGeneration = _scene?.ContentGeneration ?? 0;
            Callable.From(() =>
            {
                try
                {
                    if (_scene != null
                        && GodotObject.IsInstanceValid(_scene)
                        && _scene.Content.Loaded
                        && _scene.ContentGeneration == contentGeneration
                        && mappingSync != null)
                    {
                        ViewerLog.Print("MaterialMapping apply start (id=" + mappingSync.mapping_id + ")");
                        _scene.ApplySyncedMaterialMapping(mappingSync);
                        ViewerLog.Print("MaterialMapping apply complete");
                    }
                }
                catch (Exception ex)
                {
                    ViewerLog.PrintErr("[Viewer] Material mapping sync failed: " + ex);
                }
            }).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.SETTINGS_CHANGED)
        {
            lock (_lock)
            {
                _showCameraPosition = packet.show_camera_position;
                ApplyViewerSettings(packet);
                ApplyActiveComposite(packet);
                _pendingNavMeshState = packet.show_navmesh_state;
                _pendingCoverState = packet.show_cover_state;
                _stateInfoDirty = true;
                if (RenderFilters.ApplySceneFiltersFromPacket(packet.scene_render_filters))
                    MarkSceneFiltersDirty();
                if (packet.box_render_filters != null)
                    RenderFilters.ApplyFromPacket(packet.box_render_filters);
                MarkRenderFiltersDirty(null);
            }
            Callable.From(ApplyCameraSettingsFollowState).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.ZONES_CHANGED)
        {
            //Nothing but the table: it carries no path, so it must not disturb the selection
            LevelViewerZoneHighlight.SetZones(packet.zones);
            lock (_lock)
            {
                PreviewVisibilitySettings.ShowZones = packet.show_zones;
                _zonesDirty = true;
            }
            WakePhysicsProcess();
            return;
        }

        if (packet.packet_event == PacketEvent.ANIMATION_PREVIEW)
        {
            /* Nothing but the preview: it carries no path, so like the zone table it must not disturb
               the selection. Moving nodes belongs on the main thread. */
            bool previewActive = packet.animation_preview_active;
            List<SyncedAnimationTarget> previewTargets = packet.animation_preview;
            Callable.From(() =>
            {
                try
                {
                    AnimationPreview.Apply(_scene, previewActive, previewTargets);
                    //A camera being looked through may have just been moved by it: the view goes with it
                    if (FindCamera() is LevelViewerCamera camera)
                        camera.WakeForLookThrough();
                }
                catch (Exception ex)
                {
                    ViewerLog.PrintErr("[Viewer] Animation preview failed: " + ex);
                }
            }).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.COMPOSITE_MARKUP)
        {
            //The markup set alone: the selection it carries is only for viewers from before this
            string markupLevel = packet.level_name;
            List<SyncedCompositeMarkup> markup = packet.composite_markup;
            Callable.From(() =>
            {
                try
                {
                    if (_scene != null && GodotObject.IsInstanceValid(_scene))
                        _scene.SetCompositeMarkup(markupLevel, markup);
                    LevelViewerRenderIdleThrottle.NotifyUserActivity();
                }
                catch (Exception ex)
                {
                    ViewerLog.PrintErr("[Viewer] Composite markup failed: " + ex);
                }
            }).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.BRUSH_EDIT)
        {
            //The selected brush's bounds for its face handles (or none). Its selection is the selected entity already.
            bool brushActive = packet.brush_edit_active;
            uint brushEntity = packet.brush_edit_entity;
            float[] brushMin = packet.brush_edit_min, brushMax = packet.brush_edit_max;
            int brushKind = packet.brush_edit_kind;
            float[] brushVertices = packet.brush_edit_vertices;
            int[] brushEdges = packet.brush_edit_edges;
            Callable.From(() =>
            {
                try
                {
                    BrushHandles.Apply(_scene, brushActive, brushEntity, brushMin, brushMax, brushKind, brushVertices, brushEdges);
                    LevelViewerRenderIdleThrottle.NotifyUserActivity();
                }
                catch (Exception ex)
                {
                    ViewerLog.PrintErr("[Viewer] Brush handles failed: " + ex);
                }
            }).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.SPLINE_EDIT)
        {
            /* The spline editor's working copy. The selection it carries is only for viewers from before this, which take
               the packet as a re-sync: the spline being edited is the selected entity already, so it is left alone. */
            bool splineActive = packet.spline_edit_active;
            uint splineEntity = packet.spline_edit_entity;
            uint splineComposite = packet.composite;
            List<SplineEditPoint> splinePoints = packet.spline_edit_points;
            bool splineLoop = packet.spline_edit_loop;
            int splineSelected = packet.spline_edit_selected;
            Callable.From(() =>
            {
                try
                {
                    SplineEdit.Apply(_scene, splineActive, splineEntity, splineComposite, splinePoints, splineLoop, splineSelected);
                    LevelViewerRenderIdleThrottle.NotifyUserActivity();
                }
                catch (Exception ex)
                {
                    ViewerLog.PrintErr("[Viewer] Spline edit failed: " + ex);
                }
            }).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.LEVEL_RESOURCES_MODIFIED)
        {
            _scene?.QueueResourceSync(packet);
            return;
        }

        if (packet.packet_event == PacketEvent.LEVEL_STATE_RESOURCES_MODIFIED)
        {
            //Reads files, then rebuilds meshes from them: both belong on the main thread
            Callable.From(() => _scene?.ReloadStateResources()).CallDeferred();
            return;
        }

        if (packet.packet_event == PacketEvent.VIEWPORT_DROP_REQUEST)
        {
            HandleViewportDropRequest(packet);
            return;
        }

        if (packet.packet_event == PacketEvent.VIEWPORT_ACTION)
        {
            //Nothing but the action: the selection it carries is only there for older viewers
            HandleViewportAction(packet);
            return;
        }

        if (packet.packet_event == PacketEvent.COMPOSITE_PREVIEW_CAPTURE_REQUEST)
        {
            //Nothing but the request: it carries no path, so it must not be taken for a selection or a settings sync
            HandleCompositePreviewCaptureRequest(packet);
            return;
        }

        if (packet.packet_event == PacketEvent.VIEWPORT_SET_CAMERA)
        {
            //Nothing but where to put the camera: it must not be taken for a selection or a settings sync either
            HandleViewportSetCamera(packet);
            return;
        }

        if (packet.packet_event == PacketEvent.VIEWPORT_QUERY)
        {
            //Nothing but the question: the selection it carries is only there for older viewers
            HandleViewportQuery(packet);
            return;
        }

        if (packet.packet_event == PacketEvent.ENTITY_PARAMETER_MODIFIED
            || packet.packet_event == PacketEvent.ENTITY_MOVED
            || packet.packet_event == PacketEvent.ENTITY_RESOURCE_MODIFIED)
        {
            lock (_lock)
            {
                QueueParameterSync(packet);
            }
            return;
        }

        bool refreshCompositeFocusNow = false;
        lock (_lock)
        {
            _levelName = packet.level_name;
            _pathToAI = packet.system_folder;

            uint previousActiveCompositeId = PreviewVisibilitySettings.ActiveCompositeId;
            uint[] previousInstancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath;
            bool previousEntitySelected = _entitySelected;
            uint previousEntity = _currentEntity;
            int previousCompositeDepth = _pathComposites?.Count ?? 0;
            List<uint> previousPathComposites = _pathComposites;
            List<uint> previousPathEntities = _pathEntities;

            _pathComposites = packet.path_composites;
            _pathEntities = packet.path_entities;

            int incomingCompositeDepth = _pathComposites?.Count ?? 0;
            _syncedCompositePathDepth = incomingCompositeDepth;

            _compositeLoaded = _pathComposites != null && _pathComposites.Count != 0;
            _entitySelected = _compositeLoaded && _pathComposites.Count == _pathEntities.Count;

            _currentComposite = _compositeLoaded ? _pathComposites[_pathComposites.Count - 1] : 0;
            _currentEntity = _entitySelected ? _pathEntities[_pathEntities.Count - 1] : 0;

            List<uint> previousSelectionEntities = _selectionEntities;
            _selectionEntities = NormalizeSelectionEntities(
                packet.selection_entities, _currentEntity, _entitySelected);

            /* A TriggerSequence brings its members along to be marked with it. OpenCAGE resolves them
               at the click, so the paths arrive with the selection and are simply taken as they come. */
            List<List<uint>> previousSelectionPaths = _selectionEntityPaths;
            _selectionEntityPaths = _entitySelected ? packet.selection_entity_paths : null;

            _showCameraPosition = packet.show_camera_position;
            bool hideNestedChanged = ApplyViewerSettings(packet);
            /* On these packets `composite` names the composite the packet is ABOUT, not the one the
               editor has open; with nothing open in the editor (an import closes its tabs first) that
               id would otherwise be taken for a navigation, and every one of them costs a focus refresh
               over the whole scene. */
            bool subjectPacket = packet.packet_event == PacketEvent.COMPOSITE_ADDED
                || packet.packet_event == PacketEvent.COMPOSITE_DELETED
                || packet.packet_event == PacketEvent.COMPOSITE_CONTENTS
                || packet.packet_event == PacketEvent.ENTITY_ADDED
                || packet.packet_event == PacketEvent.ENTITY_DELETED;
            if (!subjectPacket)
                ApplyActiveComposite(packet);

            bool activeCompositeChanged = previousActiveCompositeId != PreviewVisibilitySettings.ActiveCompositeId;
            bool instancePathChanged = !PreviewVisibilitySettings.InstancePathsEqual(
                previousInstancePath,
                PreviewVisibilitySettings.ActiveInstanceEntityPath);
            bool compositePathChanged = incomingCompositeDepth != previousCompositeDepth
                || !PathsEqual(previousPathComposites, packet.path_composites);
            bool navigationChanged = activeCompositeChanged || instancePathChanged;
            /* The same entity in another placement of its composite has the same id and the same composite
               chain; only the instance path in to it differs. */
            bool selectionChanged = previousEntitySelected != _entitySelected
                || previousEntity != _currentEntity
                || compositePathChanged
                || (_entitySelected && !PathsEqual(previousPathEntities, _pathEntities))
                || !PathsEqual(previousSelectionEntities, _selectionEntities)
                || !PathListsEqual(previousSelectionPaths, _selectionEntityPaths);

            if (navigationChanged)
            {
                ResetProgressiveDeepSelectState();
                refreshCompositeFocusNow = true;
                _scene?.ResetCompositeScopedHides();
            }

            if (selectionChanged)
            {
                TryReleaseEphemeralDeepSelectAliasIfAbandoned(_currentEntity, _currentComposite);
                TrySendPendingEphemeralDeepSelectAliasRelease(null, null, false);
                _forceSelectionApply = true;
                _pendingSelectionOrigin = AlienScene.SelectionOrigin.Remote;
            }

            bool nestedVisibilityOnly = !hideNestedChanged
                && activeCompositeChanged
                && PreviewVisibilitySettings.HideNestedScriptEntities;

            _pendingNavMeshState = packet.show_navmesh_state;
            _pendingCoverState = packet.show_cover_state;
            _stateInfoDirty = true;
            if (RenderFilters.ApplySceneFiltersFromPacket(packet.scene_render_filters))
                MarkSceneFiltersDirty();
            if (packet.box_render_filters != null && RenderFilters.ApplyFromPacket(packet.box_render_filters, out HashSet<uint> changed))
            {
                if (hideNestedChanged)
                    MarkRenderFiltersDirty(null);
                else if (nestedVisibilityOnly)
                    MarkNestedVisibilityDirty(previousActiveCompositeId);
                else
                    MarkRenderFiltersDirty(changed);
            }
            else if (hideNestedChanged)
                MarkRenderFiltersDirty(null);
            else if (nestedVisibilityOnly)
                MarkNestedVisibilityDirty(previousActiveCompositeId);
        }

        //Inside a scene batch the scene is rebuilt at the end: a focus refresh over the old scene now is thrown away
        if (refreshCompositeFocusNow)
        {
            if (InSceneBatch) MarkCompositeFocusDirty();
            else ApplyCompositeFocusNow();
        }
        HandleEvent(packet);
    }

    private void HandleEvent(Packet packet)
    {
        switch (packet.packet_event)
        {
            case PacketEvent.ENTITY_ADDED:
            {
                lock (_lock)
                {
                    Composite composite = _scene.Content.Level?.Commands.Entries.FirstOrDefault(o => o.shortGUID.AsUInt32 == packet.composite);
                    if (composite != null)
                        AddEntityToComposite(composite, packet.entity, packet.entity_variant, packet.entity_function, packet.entity_pointed, packet.parameters);
                    if (InSceneBatch)
                        _sceneBatchTouched = true;
                    else
                        _entityOps.Enqueue(new EntityOp() { Add = true, Composite = new ShortGuid(packet.composite), Entity = new ShortGuid(packet.entity) });
                }
                break;
            }
            case PacketEvent.SCENE_BATCH_BEGIN:
                lock (_lock)
                {
                    if (_sceneBatchDepth++ == 0)
                    {
                        _sceneBatchTouched = false;
                        _sceneBatchRebuildQueued = false;
                    }
                }
                break;
            case PacketEvent.SCENE_BATCH_END:
            {
                bool rebuild = false;
                lock (_lock)
                {
                    if (_sceneBatchDepth > 0 && --_sceneBatchDepth == 0)
                        rebuild = _sceneBatchTouched && !_sceneBatchRebuildQueued;
                }
                /* The editor is on a different composite from the one on screen: its selection (or the
                   reload the import ends with, held behind a resource sync) is on its way and rebuilds
                   the scene as that composite - rebuilding the old one first would be thrown away.
                   Which composite the editor is on is where its path starts: stepped down, the composite
                   it has open is one nested in the composite on screen, and taking that for a switch
                   left whatever the batch added or removed off screen until the next populate. With
                   nothing open (composite 0) the path is only what the closed view left behind, so that
                   always rebuilds, as it did before. */
                uint editorRoot = packet.composite == 0 ? 0 : (packet.path_composites != null && packet.path_composites.Count > 0 ? packet.path_composites[0] : packet.composite);
                if (rebuild && editorRoot != 0 && _scene != null && _scene.CompositeID != 0 && editorRoot != _scene.CompositeID)
                    rebuild = false;
                if (rebuild)
                {
                    ViewerLog.Print("Scene batch ended without a rebuild: rebuilding the composite on screen");
                    Callable.From(() => _scene?.RebuildLoadedComposite()).CallDeferred();
                }
                break;
            }
            case PacketEvent.COMPOSITE_CONTENTS:
            {
                /* A composite that arrived populated (an import): all of it at once, where ENTITY_ADDED
                   is one entity at a time. Nothing is on screen for it yet - a COMPOSITE_RELOADED follows
                   when it is the one open - so this only fills in the script's copy. */
                lock (_lock)
                {
                    Composite composite = _scene.Content.Level?.Commands.Entries.FirstOrDefault(o => o.shortGUID.AsUInt32 == packet.composite);
                    if (composite != null)
                    {
                        if (string.IsNullOrEmpty(composite.name) && !string.IsNullOrEmpty(packet.composite_name))
                            composite.name = packet.composite_name;
                        int added = 0;
                        foreach (EntityRecord record in packet.composite_entities ?? new List<EntityRecord>())
                        {
                            if (record == null)
                                continue;
                            if (AddEntityToComposite(composite, record.entity, record.entity_variant, record.entity_function, record.entity_pointed, record.parameters))
                                added++;
                            if (!InSceneBatch)
                                _entityOps.Enqueue(new EntityOp() { Add = true, Composite = new ShortGuid(packet.composite), Entity = new ShortGuid(record.entity) });
                        }
                        if (InSceneBatch)
                            _sceneBatchTouched = true;
                        ViewerLog.Print("Added " + added + " entities to composite " + (string.IsNullOrEmpty(composite.name) ? composite.shortGUID.ToByteString() : composite.name));
                    }
                }
                break;
            }
            case PacketEvent.ENTITY_DELETED:
                RemoveDeletedEntity(packet);
                break;
            case PacketEvent.COMPOSITE_ADDED:
            {
                lock (_lock)
                {
                    _scene.Content.Level?.Commands.Entries.Add(new Composite() { shortGUID = new ShortGuid(packet.composite), name = packet.composite_name ?? "" });
                }
                break;
            }
            case PacketEvent.COMPOSITE_DELETED:
            {
                lock (_lock)
                {
                    /* Its entities leave with it: an undone Create Composite Variant or refactor drops a composite without an
                       ENTITY_DELETED for each, and the redo brings it back as new objects - the override materials and the
                       mapping index kept the old ones until the next populate, and the index answered with them. */
                    Commands commands = _scene.Content.Level?.Commands;
                    if (commands != null)
                    {
                        foreach (Composite removed in commands.Entries.Where(o => o.shortGUID == new ShortGuid(packet.composite)).ToList())
                        {
                            _scene.ForgetModelReferenceOverrideMaterials(removed);
                            ModelReferenceMaterialMapping.NoteCompositeRemoved(commands, removed);
                        }
                    }
                    _scene.Content.Level?.Commands.Entries.RemoveAll(o => o.shortGUID == new ShortGuid(packet.composite));
                    if (InSceneBatch)
                        _sceneBatchTouched = true;
                    else
                        _entityOps.Enqueue(new EntityOp() { RemoveComposite = true, Composite = new ShortGuid(packet.composite) });
                }
                break;
            }
            case PacketEvent.LEVEL_LOADED:
            {
                bool skipReload;
                lock (_lock)
                {
                    skipReload = !packet.level_reload && ShouldSkipLevelReload(packet.level_name, packet.system_folder);
                    if (!skipReload)
                    {
                        _didLoadLevel = true;
                        /* Only a forced load says which scene, and stays forced until it is queued: a save's LEVEL_LOADED reaching
                           a viewer still on its way into the level (drained in the same pass as a reconnect's) must not take back
                           the reload or the scene the reconnect asked for */
                        _levelReloadForced |= packet.level_reload;
                        if (packet.level_reload)
                            _levelLoadSceneRoot = packet.level_scene_root;
                        _viewerOriginatedEntityAdds.Clear();
                        _releasedEphemeralAliases.Clear();
                    }
                    ResetSceneBatch("level loaded");
                }

                if (skipReload)
                    break;

                Callable.From(() =>
                {
                    string label = string.IsNullOrWhiteSpace(_levelName) ? "level" : _levelName;
                    _scene.ShowLoadingMessage("Loading level " + label + "...");
                }).CallDeferred();
                break;
            }
            case PacketEvent.COMPOSITE_SELECTED:
                NameComposite(packet);
                if (ShouldQueueScenePopulate(packet))
                {
                    uint compositeId = packet.composite;
                    //A root switch after a reconnect's LEVEL_LOADED, before its load is queued: newer than the scene it named
                    lock (_lock)
                    {
                        if (_didLoadLevel && _levelLoadSceneRoot != 0)
                            _levelLoadSceneRoot = compositeId;
                    }
                    Callable.From(() => _scene?.QueuePopulateComposite(new ShortGuid(compositeId))).CallDeferred();
                }
                break;
            case PacketEvent.COMPOSITE_RELOADED:
            {
                /* OpenCAGE asks for the composite on screen to be built again from what it has now sent.
                   It does this after an import: the composite was opened (and populated here, empty) before
                   its contents could go, and the entities that then arrived one by one leave a nested
                   instance's own contents off screen - only a populate walks them. Hierarchy navigation
                   never comes this way (that is GENERIC_DATA_SYNC), so a root switch is all this can be -
                   or the composite a path starts from: an import that closed the editor's view while it was
                   stepped down puts it back where it was and asks for the scene that path is in, the place
                   to land in the same packet (already taken above, for the populate to land at). */
                NameComposite(packet);
                if (packet.composite != 0 && (packet.path_composites == null || packet.path_composites.Count <= 1 || packet.path_composites[0] == packet.composite))
                {
                    uint compositeId = packet.composite;
                    lock (_lock) { if (InSceneBatch) _sceneBatchRebuildQueued = true; }
                    Callable.From(() => _scene?.QueuePopulateComposite(new ShortGuid(compositeId), true)).CallDeferred();
                }
                break;
            }
        }
    }

    private bool _compositePreviewCaptureRunning;

    /* The previews are taken from the scene, so the batch runs on the main thread, one at a time: a
       request that lands while one is running is answered straight away with every composite Failed
       rather than queued behind it - whoever sent it (a run over every level) is waiting on the answer. */
    private void HandleCompositePreviewCaptureRequest(Packet packet)
    {
        uint requestId = packet.preview_request_id;
        List<uint> composites = packet.preview_composites == null ? new List<uint>() : new List<uint>(packet.preview_composites);
        string outputDir = packet.preview_output_dir ?? "";
        int size = packet.preview_size;
        bool skipExisting = packet.preview_skip_existing;
        bool restoreView = packet.preview_restore_view;
        Callable.From(() => RunCompositePreviewCapture(requestId, composites, outputDir, size, skipExisting, restoreView)).CallDeferred();
    }

    private async void RunCompositePreviewCapture(uint requestId, List<uint> composites, string outputDir, int size, bool skipExisting, bool restoreView)
    {
        // async void: an escaping exception would take the process down, so everything is caught here
        List<CompositePreviewResult> results;
        try
        {
            if (_scene == null)
            {
                results = new List<CompositePreviewResult>();
            }
            else if (_compositePreviewCaptureRunning)
            {
                ViewerLog.PrintErr("[Preview] Request " + requestId + " refused: a capture batch is already running.");
                results = _scene.BuildFailedPreviewResults(composites);
            }
            else
            {
                _compositePreviewCaptureRunning = true;
                try
                {
                    results = await _scene.CapturePreviewsAsync(composites, outputDir, size, skipExisting, restoreView);
                }
                finally
                {
                    _compositePreviewCaptureRunning = false;
                }
            }
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Preview] Request " + requestId + " failed: " + ex);
            results = _scene != null ? _scene.BuildFailedPreviewResults(composites) : new List<CompositePreviewResult>();
        }

        SendMessage(new Packet(PacketEvent.COMPOSITE_PREVIEW_CAPTURED)
        {
            preview_request_id = requestId,
            preview_output_dir = outputDir,
            preview_results = results,
        });
    }

    private void QueueParameterSync(Packet packet)
    {
        if (_scene?.Content?.Level == null)
            return;

        // Don't apply position echoes that were caused by our own gizmo drag.
        if (_suppressParameterResync && packet.parameters?.Count > 0)
        {
            bool allPosition = true;
            foreach (SyncedParameter p in packet.parameters)
            {
                if (ParameterSync.GetDataType(p) != DataType.TRANSFORM)
                {
                    allPosition = false;
                    break;
                }
            }
            if (allPosition)
                return;
        }

        ShortGuid entityID = new ShortGuid(packet.entity);
        ShortGuid compositeID = new ShortGuid(packet.composite);
        Composite composite = _scene.Content.Level.Commands.Entries.FirstOrDefault(o => o.shortGUID == compositeID);
        if (composite == null)
            return;

        Entity entity = GetEntity(composite, entityID, packet.entity_variant);
        if (entity == null)
            return;

        List<SyncedParameter> syncs = new List<SyncedParameter>();
        if (packet.parameters != null && packet.parameters.Count > 0)
            syncs.AddRange(packet.parameters);
        else
            syncs.AddRange(BuildLegacySyncedParameters(packet, entity));

        foreach (SyncedParameter sync in syncs)
        {
            if (sync == null)
                continue;

            if (ParameterSync.GetDataType(sync) == DataType.RESOURCE &&
                (sync.renderable == null || sync.renderable.Count == 0) &&
                packet.renderable != null && packet.renderable.Count > 0)
            {
                foreach (Tuple<int, int> element in packet.renderable)
                {
                    sync.renderable.Add(new RenderableSyncElement()
                    {
                        model_index = element.Item1,
                        material_index = element.Item2,
                    });
                }
            }

            bool fromPointer = false;
            bool pointedOverride = false;
            ShortGuid visualCompositeID = compositeID;
            ShortGuid visualEntityID = entityID;
            Node3D visualLimitNode = null;

            DataType syncDataType = ParameterSync.GetDataType(sync);
            if (syncDataType == DataType.TRANSFORM || syncDataType == DataType.RESOURCE)
            {
                switch (entity.variant)
                {
                    case EntityVariant.PROXY:
                        HandlePointedEntity(sync, out visualEntityID, out visualCompositeID, ((ProxyEntity)entity).proxy, _scene.Content.Level.Commands.EntryPoints[0], out fromPointer, out pointedOverride);
                        break;
                    case EntityVariant.ALIAS:
                        HandlePointedEntity(sync, out visualEntityID, out visualCompositeID, ((AliasEntity)entity).alias, composite, out fromPointer, out pointedOverride);
                        visualLimitNode = _scene.TryResolveAliasOverrideNode(packet.path_entities);
                        break;
                }
            }

            ParameterSyncKey key = new ParameterSyncKey()
            {
                CompositeId = compositeID.AsUInt32,
                EntityId = entityID.AsUInt32,
                ParameterName = sync.name,
            };

            _pendingParameterSyncs[key] = new PendingParameterSync()
            {
                DataCompositeID = compositeID,
                DataEntityID = entityID,
                VisualCompositeID = visualCompositeID,
                VisualEntityID = visualEntityID,
                Sync = sync,
                FromPointer = fromPointer,
                PointedOverride = pointedOverride,
                VisualLimitNode = visualLimitNode,
            };
        }
    }

    private void FlushPendingParameterSyncs()
    {
        if (_scene == null)
            return;

        List<PendingParameterSync> pendingParameterSyncs = null;
        lock (_lock)
        {
            if (_pendingParameterSyncs.Count == 0)
                return;

            pendingParameterSyncs = new List<PendingParameterSync>(_pendingParameterSyncs.Values);
            _pendingParameterSyncs.Clear();
        }

        for (int i = 0; i < pendingParameterSyncs.Count; i++)
        {
            PendingParameterSync pending = pendingParameterSyncs[i];
            try
            {
                _scene.ApplyEntityParameter(
                    pending.DataCompositeID,
                    pending.DataEntityID,
                    pending.Sync,
                    pending.VisualCompositeID,
                    pending.VisualEntityID,
                    pending.FromPointer,
                    pending.PointedOverride,
                    pending.VisualLimitNode);

                if (!pending.Sync.removed)
                    TryCommitEphemeralDeepSelectAliasAfterParameterSync(
                        pending.DataCompositeID.AsUInt32,
                        pending.DataEntityID.AsUInt32);
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("[Viewer] Parameter sync failed: " + ex);
            }
        }

        try
        {
            _scene.RefreshEntityHighlights();
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] Alias refresh after sync failed: " + ex);
        }
    }

    private List<SyncedParameter> BuildLegacySyncedParameters(Packet packet, Entity entity)
    {
        List<SyncedParameter> syncs = new List<SyncedParameter>();
        switch (packet.packet_event)
        {
            case PacketEvent.ENTITY_MOVED:
            {
                SyncedParameter transformSync = new SyncedParameter()
                {
                    name = ShortGuidUtils.Generate("position").AsUInt32,
                    removed = !packet.has_transform,
                    data_type = (uint)DataType.TRANSFORM,
                };
                if (packet.has_transform)
                {
                    transformSync.vector3_a = new float[] { packet.position.X, packet.position.Y, packet.position.Z };
                    transformSync.vector3_b = new float[] { packet.rotation.X, packet.rotation.Y, packet.rotation.Z };
                }
                syncs.Add(transformSync);
                break;
            }
            case PacketEvent.ENTITY_RESOURCE_MODIFIED:
            {
                SyncedParameter resourceSync = new SyncedParameter()
                {
                    name = ShortGuidUtils.Generate("resource").AsUInt32,
                    removed = false,
                    data_type = (uint)DataType.RESOURCE,
                };
                foreach (Tuple<int, int> element in packet.renderable)
                {
                    resourceSync.renderable.Add(new RenderableSyncElement()
                    {
                        model_index = element.Item1,
                        material_index = element.Item2,
                    });
                }
                syncs.Add(resourceSync);
                break;
            }
        }
        return syncs;
    }

    private Entity GetEntity(Composite composite, ShortGuid entityID, EntityVariant variant)
    {
        switch (variant)
        {
            case EntityVariant.FUNCTION:
                return composite.functions.FirstOrDefault(o => o.shortGUID == entityID);
            case EntityVariant.VARIABLE:
                return composite.variables.FirstOrDefault(o => o.shortGUID == entityID);
            case EntityVariant.ALIAS:
                return composite.aliases.FirstOrDefault(o => o.shortGUID == entityID);
            case EntityVariant.PROXY:
                return composite.proxies.FirstOrDefault(o => o.shortGUID == entityID);
        }
        return null;
    }

    private void HandlePointedEntity(SyncedParameter sync, out ShortGuid entityID, out ShortGuid compositeID, EntityPath path, Composite startComposite, out bool fromPointer, out bool pointedOverride)
    {
        (Composite pComp, Entity pEnt) = _scene.Content.Level.Commands.Utils.GetResolvedTarget(_scene.Content.Level.Commands.Utils.ResolveAliasOrProxy(path, startComposite));
        entityID = pEnt != null ? pEnt.shortGUID : ShortGuid.Invalid;
        compositeID = pComp != null ? pComp.shortGUID : ShortGuid.Invalid;
        fromPointer = true;
        pointedOverride = !sync.removed;
    }

    private static readonly StringName ViewerWaterGlobal = new StringName("viewer_water");
    private static readonly StringName ViewerPlanetsGlobal = new StringName("viewer_planets");

    //A viewer_* shader global switched on or off, with the frame drawn again (in low processor mode nothing else would)
    private static void SetGlobalSwitch(StringName global, bool on)
    {
        RenderingServer.GlobalShaderParameterSet(global, on ? 1f : 0f);
        LevelViewerRenderIdleThrottle.NotifyUserActivity();
    }

    private bool ApplyViewerSettings(Packet packet)
    {
        _focusOnSelected = packet.focus_object;
        _fixCameraToSelected = packet.fix_camera_to_selected;
        if (_fixCameraToSelected && !_focusOnSelected)
            _focusOnSelected = true;

        bool hideNestedChanged = _hideNestedScriptEntities != packet.hide_nested_script_entities;
        _hideNestedScriptEntities = packet.hide_nested_script_entities;
        PreviewVisibilitySettings.HideNestedScriptEntities = _hideNestedScriptEntities;

        bool highlightChanged = PreviewVisibilitySettings.HighlightAliases != packet.highlight_aliases
            || PreviewVisibilitySettings.HighlightProxies != packet.highlight_proxies;
        PreviewVisibilitySettings.HighlightAliases = packet.highlight_aliases;
        PreviewVisibilitySettings.HighlightProxies = packet.highlight_proxies;

        if (PreviewVisibilitySettings.ShowZones != packet.show_zones)
        {
            PreviewVisibilitySettings.ShowZones = packet.show_zones;

            /* Only act on it here when it is going OFF, which is a straight clear. Switching it ON is
               always followed by a ZONES_CHANGED carrying a freshly calculated table, and rebuilding
               now would colour the level from whatever table was left over from last time. */
            if (!packet.show_zones)
                _zonesDirty = true;
        }

        LevelViewerTransformSnap.GridSize = packet.transform_grid_snap > 0f ? packet.transform_grid_snap : 0f;
        LevelViewerTransformSnap.RotationDegrees = packet.rotation_snap_degrees > 0f ? packet.rotation_snap_degrees : 0f;
        LevelViewerTransformSnap.VertexAlways = packet.transform_vertex_snap;

        //Marking the selection builds nodes, so it belongs on the main thread - this runs on the socket's
        LevelViewerHighlightMode highlightMode =
            LevelViewerViewportDefinitions.NormalizeHighlightMode(packet.selection_highlight_mode);
        if (PreviewVisibilitySettings.SelectionHighlightMode != highlightMode)
            Callable.From(() => LevelViewerSelection.SetMode(highlightMode)).CallDeferred();

        //The sky swaps the environment's background and shows or hides a node: main thread as well
        if (PreviewVisibilitySettings.RenderGalaxy != packet.render_galaxy)
        {
            bool renderGalaxy = packet.render_galaxy;
            PreviewVisibilitySettings.RenderGalaxy = renderGalaxy;
            Callable.From(() => LevelViewerGalaxy.SetEnabled(_scene, renderGalaxy)).CallDeferred();
        }
        if (PreviewVisibilitySettings.RenderFog != packet.render_fog)
        {
            bool renderFog = packet.render_fog;
            PreviewVisibilitySettings.RenderFog = renderFog;
            Callable.From(() => LevelViewerFog.SetEnabled(renderFog)).CallDeferred();
        }
        //Water and planets are shader globals (project.godot's viewer_water / viewer_planets, 1 to draw them): main thread too
        if (PreviewVisibilitySettings.RenderWater != packet.render_water)
        {
            bool renderWater = packet.render_water;
            PreviewVisibilitySettings.RenderWater = renderWater;
            Callable.From(() => SetGlobalSwitch(ViewerWaterGlobal, renderWater)).CallDeferred();
        }
        //Planets are drawn in the galaxy's sky: Render Galaxy off takes them off too, whatever Render Planets says
        bool renderPlanets = packet.render_planets && packet.render_galaxy;
        if (PreviewVisibilitySettings.RenderPlanets != renderPlanets)
        {
            PreviewVisibilitySettings.RenderPlanets = renderPlanets;
            Callable.From(() => SetGlobalSwitch(ViewerPlanetsGlobal, renderPlanets)).CallDeferred();
        }
        //Read by LevelViewerPlanarReflection each frame, which falls back to the screen-space reflection while it is off
        if (PreviewVisibilitySettings.PlanarReflections != packet.planar_reflections)
        {
            PreviewVisibilitySettings.PlanarReflections = packet.planar_reflections;
            Callable.From(() => LevelViewerRenderIdleThrottle.NotifyUserActivity()).CallDeferred();
        }
        //Draw distance: every culled mesh in the scene gets its new distance, so main thread too
        LevelViewerDrawDistance drawDistance = LevelViewerViewportDefinitions.NormalizeDrawDistance(packet.draw_distance);
        if (drawDistance != _drawDistance)
        {
            _drawDistance = drawDistance;
            Callable.From(() => LevelViewerMeshUtil.SetDrawDistancePreset(drawDistance, GetTree())).CallDeferred();
        }
        //Set on the window's viewport, so main thread too. Always on the first settings: the project's own is none at all
        LevelViewerAntialiasMode antialias = LevelViewerViewportDefinitions.NormalizeAntialiasMode(packet.antialias_mode);
        if (!_antialiasApplied || LevelViewerAntialiasing.Mode != antialias)
        {
            _antialiasApplied = true;
            Callable.From(() => LevelViewerAntialiasing.Apply(GetViewport(), antialias)).CallDeferred();
        }

        /* Switched on, the pose goes straight away rather than when the camera next moves: the game goes to the viewport
           the moment it starts following it. The camera is the main thread's, and this runs on the socket's. */
        bool streamCameraPose = packet.stream_camera_pose;
        if (streamCameraPose != _streamCameraPose)
        {
            _streamCameraPose = streamCameraPose;
            if (streamCameraPose)
                Callable.From(RestartCameraPoseStream).CallDeferred();
        }

        ApplyCameraFollowsGame(packet.camera_follows_game);

        ApplyDeepSelectModeFromPacket(packet.deep_select_mode);
        ApplyGizmoModeFromPacket(packet.gizmo_mode);
        ApplyCreateModeFromPacket(packet.create_function_type);
        ApplyMeasureModeFromPacket(packet.measure_mode);

        if (packet.model_reference_wireframe != ModelReferenceRenderSettings.WireframeEnabled)
            _scene.SetModelReferenceWireframe(packet.model_reference_wireframe);

        if (highlightChanged && _scene != null)
            _scene.RefreshEntityHighlights();

        return hideNestedChanged;
    }

    private void ApplyDeepSelectModeFromPacket(int mode)
    {
        PreviewVisibilitySettings.DeepSelectModeKind next = mode switch
        {
            1 => PreviewVisibilitySettings.DeepSelectModeKind.DeepSelect,
            2 => PreviewVisibilitySettings.DeepSelectModeKind.AdvancedDeepSelect,
            _ => PreviewVisibilitySettings.DeepSelectModeKind.None,
        };

        if (PreviewVisibilitySettings.DeepSelectMode == next)
            return;

        ResetProgressiveDeepSelectPickState();
        PreviewVisibilitySettings.DeepSelectMode = next;
    }

    private void ApplyGizmoModeFromPacket(int mode)
    {
        LevelViewerTransformGizmo.GizmoMode next = mode switch
        {
            1 => LevelViewerTransformGizmo.GizmoMode.TranslateWorld,
            2 => LevelViewerTransformGizmo.GizmoMode.RotateLocal,
            3 => LevelViewerTransformGizmo.GizmoMode.RotateWorld,
            4 => LevelViewerTransformGizmo.GizmoMode.TranslateLocal,
            _ => LevelViewerTransformGizmo.GizmoMode.None,
        };

        EnsureTransformGizmo();
        if (_transformGizmo == null || _transformGizmo.Mode == next)
            return;

        _transformGizmo.SetMode(next);
        SyncTransformGizmoToSelection();
    }

    private void ApplyCreateModeFromPacket(uint createFunctionType)
    {
        if (_createFunctionType == createFunctionType)
            return;

        _createFunctionType = createFunctionType;
        ApplyCreateModeCursor();

        if (CreateModeActive)
        {
            EnsureTransformGizmo();
            _transformGizmo?.ClearTarget();
        }
        else
        {
            SyncTransformGizmoToSelection();
        }
    }

    private void ApplyCreateModeCursor()
    {
        if (CreateModeActive)
        {
            if (_penCursorTexture == null && ResourceLoader.Exists("res://textures/cursor_pen.png"))
                _penCursorTexture = ResourceLoader.Load<Texture2D>("res://textures/cursor_pen.png");

            if (_penCursorTexture != null)
                Input.SetCustomMouseCursor(_penCursorTexture, Input.CursorShape.Arrow, new Vector2(3f, 29f));
            else
                Input.SetDefaultCursorShape(Input.CursorShape.Cross);
        }
        //Measuring: a crosshair, for putting the ruler's points down
        else if (_measureMode)
        {
            Input.SetCustomMouseCursor(null);
            Input.SetDefaultCursorShape(Input.CursorShape.Cross);
        }
        else
        {
            Input.SetCustomMouseCursor(null);
            Input.SetDefaultCursorShape(Input.CursorShape.Arrow);
        }
    }

    /// <summary>Exit entity creation mode (e.g. gizmo hotkey pressed). Safe to call when inactive.</summary>
    public void ExitCreateMode()
    {
        if (!CreateModeActive)
            return;

        _createFunctionType = 0;
        ApplyCreateModeCursor();
        SyncTransformGizmoToSelection();
    }

    /* measure_mode, from the settings a packet carries. The camera keeps the ruler, and clears it as measuring comes on
       or goes off: on the main thread, a deferred call later, which also wakes it to take the line off the screen. */
    private void ApplyMeasureModeFromPacket(bool measure)
    {
        if (_measureMode == measure)
            return;

        _measureMode = measure;
        ApplyCreateModeCursor();
        Callable.From(() => SetCameraMeasureMode(measure)).CallDeferred();
    }

    private void SetCameraMeasureMode(bool measure)
    {
        try
        {
            if (FindCamera() is LevelViewerCamera camera)
                camera.SetMeasureMode(measure);
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] Switching measuring on or off failed: " + ex);
        }
    }

    /// <summary>Stop measuring (Escape in the viewport). The camera clears its ruler itself. Main thread.</summary>
    public void ExitMeasureMode()
    {
        if (!_measureMode)
            return;

        _measureMode = false;
        ApplyCreateModeCursor();
    }

    /// <summary>
    /// Delete in the viewport: ask OpenCAGE to delete what is selected - everything selected, not
    /// just the one the gizmo is on. It owns the level data, and answers with ENTITY_DELETED.
    /// </summary>
    /// <summary>
    /// Shift was held on a gizmo handle, or Ctrl+D / the context menu's Duplicate: ask OpenCAGE to
    /// duplicate the selection. It clones in place, selects the copies, and that selection reaches the
    /// gizmo as the ordinary ENTITY_SELECTED - which is what an armed shift-clone handover picks the drag
    /// up on. <paramref name="gesture"/> is the shift-clone's drag, so the copies and their move undo as
    /// one step; 0 for a plain duplicate. Payload matches a delete request.
    /// </summary>
    public void SendEntityDuplicateRequest(uint gesture = 0)
    {
        uint compositeId;
        uint entityId;
        bool entitySelected;
        List<uint> selection;
        lock (_lock)
        {
            compositeId = _currentComposite;
            entityId = _currentEntity;
            entitySelected = _entitySelected;
            selection = new List<uint>(_selectionEntities);
        }

        if (!entitySelected || entityId == 0 || compositeId == 0)
            return;

        Packet packet = new Packet(PacketEvent.ENTITY_DUPLICATE_REQUEST)
        {
            composite = compositeId,
            entity = entityId,
            gesture = gesture,
        };
        if (selection.Count > 1)
            packet.selection_entities = selection;

        TryFillEntityMetadata(packet);
        SendMessage(packet);
    }

    /// <summary>
    /// Files dropped on the viewport window. This window is Godot's own OLE drop target, so a drop
    /// here never reaches the WinForms host; OpenCAGE opens what it recognises (its package files).
    /// </summary>
    private void OnViewportFilesDropped(string[] files)
    {
        if (files == null || files.Length == 0)
            return;
        Packet packet = new Packet(PacketEvent.FILES_DROPPED);
        packet.dropped_files = new List<string>(files);
        SendMessage(packet);
    }

    /// <summary>Nearest scene vertex to the cursor, for the gizmo's vertex snap. The dragged targets are excluded.</summary>
    private Vector3? ProvideNearestVertex(Vector2 mousePos, IReadOnlyList<Node3D> dragTargets)
    {
        if (_scene?.Content?.Level == null)
            return null;

        Camera3D camera = FindCamera();
        if (camera == null || !GodotObject.IsInstanceValid(camera))
            return null;

        bool ExcludeOwner(Node3D owner)
        {
            if (owner == null || dragTargets == null)
                return false;
            for (int i = 0; i < dragTargets.Count; i++)
            {
                Node3D target = dragTargets[i];
                if (target == null || !GodotObject.IsInstanceValid(target))
                    continue;
                if (owner == target || target.IsAncestorOf(owner))
                    return true;
                if (target is EntityOverride entityOverride && entityOverride.PointedEntity != null
                    && (owner == entityOverride.PointedEntity || entityOverride.PointedEntity.IsAncestorOf(owner)))
                    return true;
            }
            return false;
        }

        if (LevelViewerPick.TryPickNearestVertex(camera, mousePos, _scene.ParentNode,
                _scene.Content.Level.Commands, ExcludeOwner, out Vector3 worldVertex))
            return worldVertex;
        return null;
    }

    /// <summary>Whether <see cref="SnapSelectionToFloor"/> has anything it may move.</summary>
    public bool CanSnapSelectionToFloor()
    {
        if (_scene == null || CreateModeActive)
            return false;
        if (_transformGizmo != null && _transformGizmo.IsDragging)
            return false;

        List<Node3D> targets = new List<Node3D>();
        _scene.GetSelectedEntities(targets, null);
        for (int i = 0; i < targets.Count; i++)
        {
            if (_scene.SupportsTransformGizmo(targets[i]))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Shift+End: rest every selected entity on the nearest floor. Built exactly as
    /// <see cref="SyncTransformGizmoToSelection"/> builds its targets, so the entity ids line up with
    /// what <see cref="OnGizmoTransformChanged"/> writes; the move goes out the ordinary gizmo path, so
    /// it is undoable - as one step, like a drag - hits every instance, and becomes a keyframe under
    /// Animation Mode like any drag.
    /// </summary>
    public void SnapSelectionToFloor()
    {
        if (_scene == null || CreateModeActive)
            return;
        if (_transformGizmo != null && _transformGizmo.IsDragging)
            return;

        List<Node3D> targets = new List<Node3D>();
        List<uint> targetEntityIds = new List<uint>();
        _scene.GetSelectedEntities(targets, targetEntityIds);
        for (int i = targets.Count - 1; i >= 0; i--)
        {
            if (_scene.SupportsTransformGizmo(targets[i]))
                continue;
            targets.RemoveAt(i);
            targetEntityIds.RemoveAt(i);
        }
        if (targets.Count == 0)
            return;

        _gizmoTargetEntityIds = targetEntityIds;
        Commands commands = _scene.Content.Level?.Commands;
        uint gesture = LevelViewerTransformGizmo.NextGesture();

        LevelViewerPick.BeginBatchPickBoundsInvalidation();
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                Node3D target = targets[i];
                if (target == null || !GodotObject.IsInstanceValid(target))
                    continue;
                if (!LevelViewerPick.TrySnapToFloor(target, _scene.ParentNode, commands, out Vector3 global))
                    continue;

                target.GlobalPosition = global;
                OnGizmoTransformChanged(i, target.Position, target.RotationDegrees, gesture);
                OnGizmoDragCommitted(target);
            }
        }
        finally
        {
            LevelViewerPick.EndBatchPickBoundsInvalidation();
        }

        SyncTransformGizmoToSelection();
    }

    public void SendEntityDeleteRequest()
    {
        uint compositeId;
        uint entityId;
        bool entitySelected;
        List<uint> selection;
        lock (_lock)
        {
            compositeId = _currentComposite;
            entityId = _currentEntity;
            entitySelected = _entitySelected;
            selection = new List<uint>(_selectionEntities);
        }

        if (!entitySelected || entityId == 0 || compositeId == 0)
            return;

        Packet packet = new Packet(PacketEvent.ENTITY_DELETE_REQUEST)
        {
            composite = compositeId,
            entity = entityId,
        };
        if (selection.Count > 1)
            packet.selection_entities = selection;

        TryFillEntityMetadata(packet);
        SendMessage(packet);
        ScheduleEmbeddedInputFocusRestore();
    }

    /// <summary>
    /// Ctrl+C in the viewport: copy the selection to OpenCAGE's shared entity clipboard. The primary
    /// entity travels as the packet's entity; a ctrl-click selection of several travels the way a
    /// delete does, in selection_entities, so a paste brings all of them back rather than one.
    /// </summary>
    public void SendEntityClipboardCopy()
    {
        uint compositeId;
        uint entityId;
        bool entitySelected;
        List<uint> selection;
        lock (_lock)
        {
            compositeId = _currentComposite;
            entityId = _currentEntity;
            entitySelected = _entitySelected;
            selection = new List<uint>(_selectionEntities);
        }

        if (!entitySelected || compositeId == 0 || entityId == 0)
            return;

        Packet packet = new Packet(PacketEvent.ENTITY_CLIPBOARD_COPY)
        {
            composite = compositeId,
            entity = entityId,
        };
        if (selection.Count > 1)
            packet.selection_entities = selection;
        SendMessage(packet);
    }

    /// <summary>Something is selected for Copy, Duplicate, Delete and Deselect All to act on - the same test each of their requests makes.</summary>
    public bool HasEntitySelection
    {
        get
        {
            lock (_lock)
                return _entitySelected && _currentEntity != 0 && _currentComposite != 0;
        }
    }

    /// <summary>A paste has somewhere to go, and OpenCAGE hasn't said its clipboard is empty.</summary>
    public bool CanPasteEntities
    {
        get
        {
            lock (_lock)
                return _compositeLoaded && _currentComposite != 0 && _entityClipboardHasContent != false;
        }
    }

    /// <summary>Ctrl+V in the viewport: ask OpenCAGE to paste its entity clipboard into the current composite.</summary>
    public void SendEntityClipboardPaste()
    {
        uint compositeId;
        bool compositeLoaded;
        lock (_lock)
        {
            compositeId = _currentComposite;
            compositeLoaded = _compositeLoaded;
        }

        if (!compositeLoaded || compositeId == 0)
            return;

        SendMessage(new Packet(PacketEvent.ENTITY_CLIPBOARD_PASTE)
        {
            composite = compositeId,
        });
    }

    /// <summary>
    /// A right click here wants the context menu (issue 704). OpenCAGE draws it, themed with the rest of the
    /// editor, so this sends only what it can't know: where the click landed, and which entries have anything
    /// to act on. False when there is no OpenCAGE to draw one - the standalone viewer has no menu.
    /// <paramref name="canFocus"/>, <paramref name="focusFramesAll"/>, <paramref name="canHide"/> and
    /// <paramref name="canUnhideAll"/> are the camera's and the scene's to answer; the rest is answered here.
    /// </summary>
    public bool SendViewportContextMenuRequest(Camera3D camera, Vector2 screenPosition, bool canFocus, bool focusFramesAll, bool canHide, bool canUnhideAll)
    {
        if (!IsWebSocketConnectedSafe())
            return false;

        Vector2 size = camera?.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (size.X <= 0f || size.Y <= 0f)
            return false;

        //A fraction of the viewport, as a drop's position travels the other way: the two sides need not share DPI
        Packet packet = new Packet(PacketEvent.VIEWPORT_CONTEXT_MENU)
        {
            context_menu_viewport_x = Mathf.Clamp(screenPosition.X / size.X, 0f, 1f),
            context_menu_viewport_y = Mathf.Clamp(screenPosition.Y / size.Y, 0f, 1f),
            context_menu_has_selection = HasEntitySelection,
            context_menu_can_paste = CanPasteEntities,
            context_menu_can_focus = canFocus,
            context_menu_focus_frames_all = focusFramesAll,
            context_menu_can_snap_to_floor = CanSnapSelectionToFloor(),
            context_menu_can_hide = canHide,
            context_menu_can_unhide_all = canUnhideAll,
            context_menu_can_step_into = CanDrillIntoCompositeAtScreen(camera, screenPosition),
            context_menu_can_select_parent = CanSelectParentComposite,
        };

        lock (_lock)
        {
            _editorContextMenuOpen = false;
            _editorContextMenuRequestedMsec = Time.GetTicksMsec();
        }
        SendMessage(packet);
        return true;
    }

    /// <summary>
    /// OpenCAGE's context menu is up over this window - or was asked for so recently that it is about to be.
    /// The next click or key here is for closing it (<see cref="DismissEditorContextMenu"/>), nothing else.
    /// </summary>
    public bool IsEditorContextMenuUp
    {
        get
        {
            lock (_lock)
            {
                if (_editorContextMenuOpen)
                    return true;
                return _editorContextMenuRequestedMsec != 0
                    && Time.GetTicksMsec() - _editorContextMenuRequestedMsec < EditorContextMenuPendingMsec;
            }
        }
    }

    /// <summary>
    /// Input arrived here while OpenCAGE's context menu was up: a menu over another process's window never
    /// sees that input, so ask for the menu to close. The caller swallows the input - a click that closes a
    /// menu is only that, as it is anywhere else in the editor.
    /// </summary>
    public void DismissEditorContextMenu()
    {
        lock (_lock)
        {
            _editorContextMenuOpen = false;
            _editorContextMenuRequestedMsec = 0;
        }
        SendMessage(new Packet(PacketEvent.VIEWPORT_CONTEXT_MENU_DISMISS));
    }

    /* OpenCAGE asks for one of this side's actions (VIEWPORT_ACTION): a context menu entry whose shortcut
       lives here, run through the very method that shortcut runs, or word that its menu opened or closed. */
    private void HandleViewportAction(Packet packet)
    {
        ViewportAction action = (ViewportAction)packet.viewport_action;
        switch (action)
        {
            case ViewportAction.None:
                return;
            case ViewportAction.ContextMenuOpened:
            case ViewportAction.ContextMenuClosed:
                lock (_lock)
                {
                    _editorContextMenuOpen = action == ViewportAction.ContextMenuOpened;
                    _editorContextMenuRequestedMsec = 0;
                }
                return;
        }

        /* Deferred, not run from inside this packet drain: the shortcut runs from input handling, between
           frames, and the scene work these do (a drill refocuses the whole scene) belongs there too, as the
           animation preview's does - not in the middle of the physics tick that is still applying packets. */
        Callable.From(() =>
        {
            try
            {
                if (FindCamera() is LevelViewerCamera camera)
                    camera.RunViewportAction(action);
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("[Viewer] Viewport action " + action + " failed: " + ex);
            }
        }).CallDeferred();
    }

    /* OpenCAGE puts the viewport camera somewhere (VIEWPORT_SET_CAMERA) - where the game's camera is, say - in the space
       VIEWER_CAMERA_POSE is sent in. Moving the camera is main-thread work, deferred as a viewport action is. */
    private void HandleViewportSetCamera(Packet packet)
    {
        //Following the game's camera, these are its poses, many a second: the newest is put on the camera, field of view and all
        if (_cameraFollowsGame)
        {
            QueueFollowedCameraPose(packet);
            return;
        }

        Vector3 position = new Vector3(packet.camera_position.X, packet.camera_position.Y, packet.camera_position.Z);
        Vector3 forward = new Vector3(packet.camera_forward.X, packet.camera_forward.Y, packet.camera_forward.Z);
        Vector3 up = new Vector3(packet.camera_up.X, packet.camera_up.Y, packet.camera_up.Z);
        float fov = packet.camera_fov;
        List<uint> lookThrough = packet.camera_look_through != null && packet.camera_look_through.Count != 0 ? new List<uint>(packet.camera_look_through) : null;
        bool follow = packet.camera_look_through_follow;
        Callable.From(() =>
        {
            try
            {
                if (FindCamera() is not LevelViewerCamera camera)
                    return;

                /* Through an entity, from where it is drawn now: an Animation Mode pose applied before this (the packets run
                   in order) is where it is. Not in the scene (yet), the pose OpenCAGE worked out stands in. */
                Node3D through = lookThrough != null && _scene != null ? _scene.FindEntityNode(lookThrough) : null;
                if (through != null)
                    camera.LookThrough(through, follow, fov);
                else
                {
                    if (lookThrough != null)
                        ViewerLog.Print("[Viewer] The entity to look through is not in the scene: the camera is placed where OpenCAGE worked out it is");
                    camera.PlaceAtLevelPose(position, forward, up, fov);
                }
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("[Viewer] Placing the camera failed: " + ex);
            }
        }).CallDeferred();
    }

    /* OpenCAGE asks where the camera is and what lies under some points or along some rays (VIEWPORT_QUERY). Answered on the
       main thread, after whatever was asked for before it (a camera placement, an animation pose) has run - deferred calls go
       in order - and sent straight away: not through the pose stream, whose newest pose would replace it. */
    private void HandleViewportQuery(Packet packet)
    {
        uint id = packet.viewport_query_id;
        if (id == 0)
            return;

        List<float[]> points = packet.viewport_pick_points != null ? new List<float[]>(packet.viewport_pick_points) : new List<float[]>();
        List<ViewportPickRay> rays = packet.viewport_pick_rays != null ? new List<ViewportPickRay>(packet.viewport_pick_rays) : new List<ViewportPickRay>();
        Callable.From(() =>
        {
            Packet answer;
            try
            {
                answer = AnswerViewportQuery(points, rays);
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("[Viewer] Answering a viewport query failed: " + ex);
                answer = new Packet(PacketEvent.VIEWER_CAMERA_POSE) { viewport_query_error = "the viewport failed to answer: " + ex.Message };
            }

            answer.viewport_query_id = id;
            SendMessage(answer);
        }).CallDeferred();
    }

    /* The answer to a VIEWPORT_QUERY: the camera, and a result per point then per ray. Main thread. */
    private Packet AnswerViewportQuery(List<float[]> points, List<ViewportPickRay> rays)
    {
        Packet answer = new Packet(PacketEvent.VIEWER_CAMERA_POSE);
        LevelViewerCamera camera = FindCamera() as LevelViewerCamera;
        if (camera == null)
        {
            answer.viewport_query_error = "the viewport has no camera";
            return answer;
        }

        Viewport viewport = camera.GetViewport();
        Vector2 size = viewport != null ? viewport.GetVisibleRect().Size : Vector2.Zero;
        answer.viewport_width = (int)size.X;
        answer.viewport_height = (int)size.Y;

        //An entity the camera follows may have moved since the camera last ran (a pose cleared just before this)
        camera.SyncPlacedView();
        if (!camera.TryGetScenePose(out Vector3 position, out Vector3 forward, out Vector3 up, out float fov, out bool inLevelSpace, out uint levelRoot, out string why))
        {
            answer.viewport_query_error = why;
            return answer;
        }

        answer.camera_position = new System.Numerics.Vector3(position.X, position.Y, position.Z);
        answer.camera_forward = new System.Numerics.Vector3(forward.X, forward.Y, forward.Z);
        answer.camera_up = new System.Numerics.Vector3(up.X, up.Y, up.Z);
        answer.camera_fov = fov;
        answer.camera_in_level_space = inLevelSpace;
        answer.camera_level_root = levelRoot;
        answer.camera_scene_composite = _scene.CompositeID;

        if (points.Count == 0 && rays.Count == 0)
            return answer;

        answer.viewport_pick_results = new List<ViewportPickResult>(points.Count + rays.Count);
        foreach (float[] point in points)
        {
            float x = point != null && point.Length > 0 ? Mathf.Clamp(point[0], 0f, 1f) : 0.5f;
            float y = point != null && point.Length > 1 ? Mathf.Clamp(point[1], 0f, 1f) : 0.5f;
            Vector2 screen = new Vector2(x * size.X, y * size.Y);
            answer.viewport_pick_results.Add(_scene.PickForQuery(camera.ProjectRayOrigin(screen), camera.ProjectRayNormal(screen), camera));
        }
        foreach (ViewportPickRay ray in rays)
        {
            //In the scene root's space on CATHODE's axes, as the camera's pose is: into Godot's world space for the cast
            Vector3 origin = ray?.origin != null && ray.origin.Length >= 3 ? new Vector3(ray.origin[0], ray.origin[1], -ray.origin[2]) : Vector3.Zero;
            Vector3 direction = ray?.direction != null && ray.direction.Length >= 3 ? new Vector3(ray.direction[0], ray.direction[1], -ray.direction[2]) : Vector3.Zero;
            Transform3D root = _scene.ParentNode.GlobalTransform;
            answer.viewport_pick_results.Add(_scene.PickForQuery(root * origin, root.Basis * direction, null));
        }
        return answer;
    }

    /* stream_camera_pose has just come on: the camera sends where it is now (main thread). */
    private void RestartCameraPoseStream()
    {
        try
        {
            if (_streamCameraPose && FindCamera() is LevelViewerCamera camera)
                camera.RestartCameraPoseStream();
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] Starting the camera pose stream failed: " + ex);
        }
    }

    /* camera_follows_game, from the settings a packet carries (or the connection going: off). Each change goes to the
       camera on the main thread, in the order it came - OpenCAGE waits for the answer to each switch-on (one
       VIEWER_CAMERA_POSE) before it sends the game's camera, so none may be folded into the next. */
    private void ApplyCameraFollowsGame(bool follows)
    {
        if (follows == _cameraFollowsGame)
            return;
        //Packets from an editor that has gone can still be waiting in the queue after its disconnect let go of the camera:
        //only a connected editor turns following on (the next one says so again as it syncs)
        if (follows && !IsWebSocketConnected)
            return;

        _cameraFollowsGame = follows;
        ViewerLog.Print(follows
            ? "[Viewer] The camera follows the game's (Live Link Camera)"
            : "[Viewer] The camera no longer follows the game's (Live Link Camera)");
        Callable.From(() => SetCameraFollowsGame(follows)).CallDeferred();
    }

    private void SetCameraFollowsGame(bool follows)
    {
        try
        {
            if (FindCamera() is LevelViewerCamera camera)
                camera.SetFollowingGameCamera(follows);
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] Switching the camera to follow the game or not failed: " + ex);
        }
    }

    /* The game's camera while the viewport follows it (VIEWPORT_SET_CAMERA with camera_follows_game on): kept as the
       newest, for one deferred call to put on the camera however many came before it ran. */
    private void QueueFollowedCameraPose(Packet packet)
    {
        lock (_followedCameraPoseLock)
        {
            _pendingFollowedCameraPose = packet;
            if (_followedCameraPoseApplyQueued)
                return;
            _followedCameraPoseApplyQueued = true;
        }

        Callable.From(ApplyPendingFollowedCameraPose).CallDeferred();
    }

    private void ApplyPendingFollowedCameraPose()
    {
        Packet packet;
        lock (_followedCameraPoseLock)
        {
            packet = _pendingFollowedCameraPose;
            _pendingFollowedCameraPose = null;
            _followedCameraPoseApplyQueued = false;
        }

        if (packet == null)
            return;

        try
        {
            if (FindCamera() is LevelViewerCamera camera)
                camera.FollowGamePose(
                    new Vector3(packet.camera_position.X, packet.camera_position.Y, packet.camera_position.Z),
                    new Vector3(packet.camera_forward.X, packet.camera_forward.Y, packet.camera_forward.Z),
                    new Vector3(packet.camera_up.X, packet.camera_up.Y, packet.camera_up.Z),
                    packet.camera_fov);
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] Following the game camera failed: " + ex);
        }
    }

    /// <summary>
    /// Where the viewport camera is, for the running game to follow (VIEWER_CAMERA_POSE): in the game's world space
    /// when <paramref name="inLevelSpace"/> (the level whose root composite is <paramref name="levelRoot"/>), with the
    /// vertical field of view in degrees. The camera calls this, rate limited, while <see cref="IsStreamingCameraPose"/>,
    /// and once when camera_follows_game comes on (the answer that says it can follow). Main thread.
    /// </summary>
    public void SendCameraPose(Vector3 position, Vector3 forward, Vector3 up, float fov, bool inLevelSpace, uint levelRoot)
    {
        Packet packet = new Packet(PacketEvent.VIEWER_CAMERA_POSE)
        {
            camera_position = new System.Numerics.Vector3(position.X, position.Y, position.Z),
            camera_forward = new System.Numerics.Vector3(forward.X, forward.Y, forward.Z),
            camera_up = new System.Numerics.Vector3(up.X, up.Y, up.Z),
            camera_fov = fov,
            camera_in_level_space = inLevelSpace,
            camera_level_root = levelRoot,
        };

        lock (_cameraPoseLock)
        {
            _pendingCameraPose = packet;
            if (_cameraPoseSendRunning)
                return;
            _cameraPoseSendRunning = true;
        }

        _ = SendPendingCameraPosesAsync();
    }

    /* Sends the newest pending pose until none is left - one in flight at a time (see _pendingCameraPose). */
    private async Task SendPendingCameraPosesAsync()
    {
        // Fire-and-forget: an escaping exception would be unobserved, and the running flag must always be let go of
        try
        {
            while (true)
            {
                Packet packet;
                lock (_cameraPoseLock)
                {
                    packet = _pendingCameraPose;
                    _pendingCameraPose = null;
                    if (packet == null)
                    {
                        _cameraPoseSendRunning = false;
                        return;
                    }
                }

                await SendMessageAsync(packet);
            }
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("Failed to send the camera pose: " + ex.Message);
            lock (_cameraPoseLock)
                _cameraPoseSendRunning = false;
        }
    }

    /// <summary>
    /// Ask OpenCAGE to undo. The stack is over there, and this window is a separate process, so with
    /// the viewport focused its Ctrl+Z never reaches the editor's own chords (issue 667).
    /// </summary>
    public void SendUndoRequest()
    {
        SendMessage(new Packet(PacketEvent.UNDO_REQUEST));
    }

    /// <summary>
    /// A shift-clone was called off (Escape mid drag, or the selection changing under it) after its copies
    /// were asked for: ask OpenCAGE to take back the step that made them - which it does only while that
    /// step, made under this <paramref name="gesture"/>, is still the latest. Otherwise the copies stay
    /// where they were made, stacked unseen on the originals.
    /// </summary>
    public void SendGestureCancelRequest(uint gesture)
    {
        if (gesture == 0)
            return;
        SendMessage(new Packet(PacketEvent.GESTURE_CANCEL_REQUEST) { gesture = gesture });
    }

    public void SendSaveRequest()
    {
        SendMessage(new Packet(PacketEvent.SAVE_REQUEST));
    }

    public void SendSaveAndBuildRequest()
    {
        SendMessage(new Packet(PacketEvent.SAVE_AND_BUILD_REQUEST));
    }

    /// <summary>Ask OpenCAGE to redo - Ctrl+Y, or Ctrl+Shift+Z.</summary>
    public void SendRedoRequest()
    {
        SendMessage(new Packet(PacketEvent.REDO_REQUEST));
    }

    /// <summary>
    /// Creation-mode click: raycast the scene for a placement position and ask OpenCAGE to create
    /// an entity of the active function type there.
    /// </summary>
    public bool TryCreateEntityAtScreen(Camera3D camera, Vector2 screenPosition)
    {
        if (!CreateModeActive || _scene == null || !_scene.Content.Loaded)
            return false;

        uint compositeId;
        bool compositeLoaded;
        lock (_lock)
        {
            compositeId = _currentComposite;
            compositeLoaded = _compositeLoaded;
        }

        if (!compositeLoaded || compositeId == 0)
            return false;

        if (!_scene.TryComputeCreatePlacement(camera, screenPosition, out Vector3 godotLocalPosition))
            return false;

        Vector3 cathodePosition = CathodeCoordinates.PositionFromGodot(godotLocalPosition);

        Packet packet = new Packet(PacketEvent.ENTITY_CREATE_REQUEST)
        {
            composite = compositeId,
            entity_function = _createFunctionType,
            has_transform = true,
            position = new System.Numerics.Vector3(cathodePosition.X, cathodePosition.Y, cathodePosition.Z),
            rotation = new System.Numerics.Vector3(0f, 0f, 0f),
        };
        SendMessage(packet);
        return true;
    }

    /// <summary>
    /// A composite dragged out of OpenCAGE's browser and dropped on the viewport, or a function type out of
    /// its entity palette. OpenCAGE can only tell us where in the viewport the drop landed - the geometry to
    /// hit is all on this side - so we raycast it exactly as creation mode does on a click and answer with
    /// the placement. What was dropped just rides along: the composite as create_composite_instance, the
    /// function type as entity_function (and echoed as drop_function_type, so OpenCAGE can tell the answer
    /// from a creation-mode click's - it admits different types for the two).
    /// </summary>
    private void HandleViewportDropRequest(Packet packet)
    {
        if ((packet.create_composite_instance == 0 && packet.drop_function_type == 0) || _scene == null || !_scene.Content.Loaded)
            return;

        uint compositeId;
        bool compositeLoaded;
        lock (_lock)
        {
            compositeId = _currentComposite;
            compositeLoaded = _compositeLoaded;
        }

        if (!compositeLoaded || compositeId == 0)
            return;

        Camera3D camera = FindCamera();
        Viewport viewport = camera?.GetViewport();
        if (viewport == null)
            return;

        Vector2 size = viewport.GetVisibleRect().Size;
        Vector2 screenPosition = new Vector2(
            Mathf.Clamp(packet.drop_viewport_x, 0f, 1f) * size.X,
            Mathf.Clamp(packet.drop_viewport_y, 0f, 1f) * size.Y);

        if (!_scene.TryComputeCreatePlacement(camera, screenPosition, out Vector3 godotLocalPosition))
            return;

        Vector3 cathodePosition = CathodeCoordinates.PositionFromGodot(godotLocalPosition);
        SendMessage(new Packet(PacketEvent.ENTITY_CREATE_REQUEST)
        {
            composite = compositeId,
            create_composite_instance = packet.create_composite_instance,
            entity_function = packet.drop_function_type,
            drop_function_type = packet.drop_function_type,
            has_transform = true,
            position = new System.Numerics.Vector3(cathodePosition.X, cathodePosition.Y, cathodePosition.Z),
            rotation = new System.Numerics.Vector3(0f, 0f, 0f),
        });
    }

    private bool ApplyActiveComposite(Packet packet)
    {
        uint activeCompositeId = _compositeLoaded && _pathComposites != null && _pathComposites.Count > 0
            ? _currentComposite
            : packet.composite;

        PreviewVisibilitySettings.SyncFromEditorPath(_pathEntities, _pathComposites, _entitySelected);

        bool changed = PreviewVisibilitySettings.ActiveCompositeId != activeCompositeId;
        PreviewVisibilitySettings.ActiveCompositeId = activeCompositeId;
        _scene?.NoteEditorActiveComposite(activeCompositeId);
        return changed;
    }

    /// <summary>
    /// Full scene repopulate is only for composite-browser root switches (COMPOSITE_SELECTED with a
    /// single composite in the path). Hierarchy drill sends GENERIC_DATA_SYNC with instance steps.
    /// </summary>
    private static bool ShouldQueueScenePopulate(Packet packet)
    {
        if (packet.packet_event != PacketEvent.COMPOSITE_SELECTED || packet.composite == 0)
            return false;

        return packet.path_composites == null || packet.path_composites.Count <= 1;
    }

    private void MarkCompositeFocusDirty()
    {
        lock (_lock)
        {
            _compositeFocusDirty = true;
        }

        WakePhysicsProcess();
    }

    private void ApplyCompositeFocusNow()
    {
        if (_scene == null || !_scene.Content.Loaded)
            return;

        _scene.RefreshCompositeFocus();
        lock (_lock)
        {
            _compositeFocusDirty = false;
            _compositeFocusRefreshScheduled = false;
        }
    }

    private bool _sceneFiltersDirty = false;
    private bool _zonesDirty = false;
    private bool _stateInfoDirty = false;
    private int _pendingNavMeshState = -1;
    private int _pendingCoverState = -1;

    /* Occlusion/collision geometry is spawned hidden, so a filter change is only a visibility flip */
    private void MarkSceneFiltersDirty()
    {
        _sceneFiltersDirty = true;
    }

    private void MarkRenderFiltersDirty(HashSet<uint> changedFunctionTypes)
    {
        _renderFiltersDirty = true;
        _nestedVisibilityDirty = false;
        _renderFiltersGeneration++;
        if (changedFunctionTypes == null || changedFunctionTypes.Count == 0)
            return;

        if (_renderFiltersChangedFunctionTypes == null)
            _renderFiltersChangedFunctionTypes = new HashSet<uint>(changedFunctionTypes);
        else
            _renderFiltersChangedFunctionTypes.UnionWith(changedFunctionTypes);
    }

    private void MarkNestedVisibilityDirty(uint previousActiveCompositeId)
    {
        _renderFiltersDirty = true;
        _nestedVisibilityDirty = true;
        _nestedVisibilityPreviousCompositeId = previousActiveCompositeId;
        _renderFiltersChangedFunctionTypes = null;
        _renderFiltersGeneration++;
    }

    private async Task ReconnectLoopAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();

        // Fire-and-forget task: an escaping exception would be unobserved. The inner try handles
        // per-attempt reconnects; this outer guard ensures nothing (even prologue failures) can
        // surface as an unobserved task exception.
        try
        {
            await ReconnectLoopBodyAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("[Viewer] Reconnect loop terminated unexpectedly: " + ex);
        }
    }

    private async Task ReconnectLoopBodyAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            _client?.Dispose();
            _client = new ClientWebSocket();

            ViewerLog.Print("Trying to connect to Commands Editor...");

            try
            {
                await _client.ConnectAsync(
                    new Uri($"ws://localhost:{_webSocketPort}/commands_editor"),
                    cancellationToken);
                ViewerLog.Print("Connected to Commands Editor!");
                ViewerLogBridge.NotifyConnected();
                lock (_lock)
                {
                    ResetSceneBatch("connected");
                    //Whatever menu the last editor had up went with it
                    _editorContextMenuOpen = false;
                    _editorContextMenuRequestedMsec = 0;
                    //...and so did the camera stream it asked for: off until this one's settings turn it on, which sends a pose straight away
                    _streamCameraPose = false;
                }

                Interlocked.Exchange(ref _lastConnectedTicks, DateTime.UtcNow.Ticks);

                bool closedByEditor = await ReceiveLoopAsync(_client, cancellationToken);

                //A close frame means OpenCAGE shut the session down on purpose - no need to wait around
                if (closedByEditor)
                {
                    RequestEditorLostShutdown("the Commands Editor closed the connection");
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("WebSocket connection error: " + ex.Message);
            }

            if (cancellationToken.IsCancellationRequested)
                break;

            ViewerLog.Print("Disconnected from Commands Editor!");

            /* The camera was following the game for the editor that went: its own controls come back now, rather than
               wait on poses that are not coming. The next editor's settings turn it on again if they say so. */
            lock (_lock)
                ApplyCameraFollowsGame(false);

            //Giving up is the watchdog thread's job - see StartEditorWatchdog. Keeping the deadline out
            //of this loop is the whole point: this loop can stall, and the deadline must not stall with it.
            if (_shutdownRequested)
                break;

            try
            {
                await Task.Delay(1500, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <returns>True if the editor closed the session cleanly (rather than the connection just dropping).</returns>
    private async Task<bool> ReceiveLoopAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[8192];
        StringBuilder messageBuilder = new StringBuilder();
        //A message arrives in chunks, and a multi-byte character can straddle two: the decoder keeps the partial character between calls
        Decoder decoder = Encoding.UTF8.GetDecoder();
        char[] chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];

        while (client.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            WebSocketReceiveResult result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

            if (result.MessageType == WebSocketMessageType.Close)
                return true;

            int decoded = decoder.GetChars(buffer, 0, result.Count, chars, 0, result.EndOfMessage);
            messageBuilder.Append(chars, 0, decoded);

            if (result.EndOfMessage)
            {
                _incomingMessages.Enqueue(messageBuilder.ToString());
                WakePhysicsProcess();
                LevelViewerRenderIdleThrottle.NotifyUserActivity();
                messageBuilder.Clear();
            }
        }

        return false;
    }

    /// <summary>
    /// Close the viewer because the editor that owns it has gone away.
    /// </summary>
    private void RequestEditorLostShutdown(string reason)
    {
        if (_shutdownRequested)
            return;
        _shutdownRequested = true;

        ViewerLog.Print("[Viewer] Closing: " + reason + ".");

        //Called from the watchdog or the connection task, so hand the actual quit to the main thread
        Callable.From(() =>
        {
            SceneTree tree = GetTree();
            if (tree != null)
                tree.Quit();
            else
                OS.Kill(OS.GetProcessId()); //not in the tree (shouldn't happen) - make sure we still exit
        }).CallDeferred();

        //...and then make sure of it. Both CallDeferred and SceneTree.Quit need the main loop to still be
        //turning, and an editor that died badly is exactly the case where it might not be. Leaving an
        //orphaned viewer behind is the one outcome this must not have, so the polite path gets a grace
        //period and then the process takes itself down from a thread that needs nothing from Godot.
        Thread forceExit = new Thread(() =>
        {
            Thread.Sleep(HardExitGraceMilliseconds);
            try
            {
                ViewerLog.PrintErr("[Viewer] Shutdown did not complete in time - exiting the hard way.");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
            catch
            {
            }
        })
        {
            Name = "OpenCAGE viewer force exit",
            IsBackground = true,
        };
        forceExit.Start();
    }

    public void SendViewerLog(string message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        SendMessage(new Packet(PacketEvent.VIEWER_LOG)
        {
            log_message = message,
            log_is_error = isError,
        });
    }

    public void NotifyViewerPopulateStarted(string levelName, uint populateToken)
    {
        SendMessageBlocking(new Packet(PacketEvent.VIEWER_POPULATE_STARTED)
        {
            level_name = levelName ?? string.Empty,
            populate_token = populateToken,
        });
    }

    public void NotifyViewerPopulateFinished(uint populateToken)
    {
        SendMessageBlocking(new Packet(PacketEvent.VIEWER_POPULATE_FINISHED)
        {
            populate_token = populateToken,
        });
    }

    /* Used for the populate start/finish packets, from the main thread. Waiting on SendMessageAsync right there could
       never finish if any part of a send completed asynchronously: its continuation (and the one that releases
       _sendLock, possibly for another send already in flight) is queued back to this main thread, which is the thread
       doing the waiting - the viewer froze for good while OpenCAGE still saw it connected. The send now runs on the
       pool (SendMessageAsync no longer resumes on the main thread either), and the wait is bounded: past it the
       packet still goes out, just later. */
    private void SendMessageBlocking(Packet content)
    {
        try
        {
            Task send = Task.Run(() => SendMessageAsync(content));
            if (!send.Wait(TimeSpan.FromSeconds(5)))
                ViewerLog.PrintErr("Websocket send of " + content.packet_event + " still pending after 5 s; carrying on");
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("Failed to send websocket message: " + (ex is AggregateException agg && agg.InnerException != null ? agg.InnerException.Message : ex.Message));
        }
    }

    public async void SendMessage(Packet content)
    {
        // async void: any escaping exception would become an unobserved exception and can
        // terminate the process, so everything must be caught here.
        try
        {
            await SendMessageAsync(content);
        }
        catch (Exception ex)
        {
            ViewerLog.PrintErr("Failed to send websocket message: " + ex.Message);
        }
    }

    public void SendViewportModeToEditor()
    {
        int gizmoMode = _transformGizmo != null
            ? (int)_transformGizmo.Mode
            : (int)LevelViewerTransformGizmo.GizmoMode.None;

        SendMessage(new Packet(PacketEvent.VIEWPORT_MODE_CHANGED)
        {
            deep_select_mode = (int)PreviewVisibilitySettings.DeepSelectMode,
            gizmo_mode = gizmoMode,
            create_function_type = _createFunctionType,
            selection_highlight_mode = (int)PreviewVisibilitySettings.SelectionHighlightMode,
            measure_mode = _measureMode,
        });
    }

    private async Task SendMessageAsync(Packet content)
    {
        // Capture locally: _connectionCts is nulled/disposed on _ExitTree, possibly from another thread.
        CancellationTokenSource cts = _connectionCts;
        if (cts == null || _client == null || _client.State != WebSocketState.Open)
            return;

        /* Serialised (and logged) here, on the caller's thread, before anything awaits: what follows may resume on the
           pool, and a packet can hold the live lists the main thread goes on changing (the path, the selection). */
        string json = JsonConvert.SerializeObject(content);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        WebSocketPacketLog.LogSent(content, json.Length);

        CancellationToken token = cts.Token;
        //Not resumed on the main thread: see SendMessageBlocking (callers' own awaits still come back to theirs)
        await _sendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_client == null || _client.State != WebSocketState.Open)
                return;

            try
            {
                await _client.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ViewerLog.PrintErr("Failed to send websocket message: " + ex.Message);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendNewAliasToEditorAsync(
        Composite ownerComposite,
        AliasEntity alias,
        List<uint> pathEntities,
        List<uint> pathComposites,
        bool entitySelected,
        List<uint> selectionEntities = null)
    {
        Packet addPacket = BuildAliasEntityAddedPacket(ownerComposite, alias, pathEntities, pathComposites, selectionEntities);
        _viewerOriginatedEntityAdds.Add(alias.shortGUID.AsUInt32);
        await SendMessageAsync(addPacket);

        /* Only now let go of the alias this one replaces. Sent the other way round, OpenCAGE deletes the
         * old alias while it is still its selection, and the ENTITY_DELETED it answers with says nothing
         * is selected - which this side reads as the new alias being abandoned too, and releases it. */
        TrySendPendingEphemeralDeepSelectAliasRelease(null, null, false);
    }

    /* A box in advanced deep select can make several aliases at once. Each goes over as its own
       ENTITY_ADDED carrying the whole selection, and all but the last say more is to come
       (selection_follows), so OpenCAGE adds each as it arrives and selects the lot once, with the last.
       Released aliases go after, as above. */
    private async Task SendNewAliasesToEditorAsync(
        Composite ownerComposite,
        List<AliasEntity> aliases,
        List<uint> pathEntities,
        List<uint> pathComposites,
        List<uint> selectionEntities)
    {
        for (int i = 0; i < aliases.Count; i++)
            _viewerOriginatedEntityAdds.Add(aliases[i].shortGUID.AsUInt32);

        for (int i = 0; i < aliases.Count; i++)
        {
            Packet addPacket = BuildAliasEntityAddedPacket(ownerComposite, aliases[i], pathEntities, pathComposites, selectionEntities);
            addPacket.selection_follows = i < aliases.Count - 1;
            await SendMessageAsync(addPacket);
        }

        TrySendPendingEphemeralDeepSelectAliasRelease(null, null, false);
    }

    private static Packet BuildSelectionPacket(List<uint> pathEntities, List<uint> pathComposites, bool entitySelected,
        List<uint> selectionEntities = null)
    {
        Packet packet = new Packet(PacketEvent.ENTITY_SELECTED)
        {
            path_entities = pathEntities ?? new List<uint>(),
            path_composites = pathComposites ?? new List<uint>(),
            composite = pathComposites != null && pathComposites.Count > 0
                ? pathComposites[pathComposites.Count - 1]
                : 0,
        };

        if (entitySelected && pathEntities != null && pathEntities.Count > 0)
            packet.entity = pathEntities[pathEntities.Count - 1];

        if (selectionEntities != null && selectionEntities.Count > 1)
            packet.selection_entities = new List<uint>(selectionEntities);

        packet.selection_input_tick = _localSelectionInputTick;
        return packet;
    }

    //When the latest selection made here (a click, a box, a key) was handled, in GetTickCount milliseconds: OpenCAGE leaves a pick
    //alone that was made before its own latest selection but reaches it after (Packet.selection_input_tick)
    private static uint _localSelectionInputTick = 0;

    /// <summary>What a viewport click does to the selection that is already there.</summary>
    public enum SelectionChange
    {
        Replace,
        Add,    //ctrl-click: joins the selection, and becomes the one the gizmo and inspector follow
        Toggle, //shift-click: leaves the selection if it is in it, joins it if it isn't
    }

    public void TryPickSelectAtScreen(Camera3D camera, Vector2 screenPosition,
        SelectionChange change = SelectionChange.Replace)
    {
        if (_scene == null || camera == null || !_scene.Content.Loaded)
            return;

        if (!_scene.TryPickSelectionTarget(camera, screenPosition, out LevelViewerPick.SelectionTarget target, out Node3D hitNode))
        {
            //Ctrl- or shift-clicking nothing leaves the selection alone rather than dropping it
            if (change == SelectionChange.Replace)
                TryClearEntitySelection();
            return;
        }

        uint activeCompositeId = PreviewVisibilitySettings.ActiveCompositeId;
        if (activeCompositeId == 0 && _pathComposites != null && _pathComposites.Count > 0)
            activeCompositeId = _pathComposites[_pathComposites.Count - 1];

        Commands commands = _scene.Content.Level.Commands;
        bool built = false;
        List<uint> pathEntities = null;
        List<uint> pathComposites = null;
        bool entitySelected;
        bool createdNewAlias = false;
        int deepSelectDepth = 0;

        switch (PreviewVisibilitySettings.DeepSelectMode)
        {
            case PreviewVisibilitySettings.DeepSelectModeKind.AdvancedDeepSelect:
                ResetProgressiveDeepSelectState();
                {
                    uint[] instancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath ?? Array.Empty<uint>();
                    if (LevelViewerPick.GetDeepSelectMaxDepth(target, activeCompositeId, instancePath, commands) > 0)
                    {
                        built = TryPickDeepSelectViaAlias(
                            target,
                            activeCompositeId,
                            commands,
                            deepSelectDepth: 0,
                            out pathEntities,
                            out pathComposites,
                            out createdNewAlias);
                    }
                    else
                    {
                        built = LevelViewerPick.TryBuildActiveCompositeSelectionPath(
                            target,
                            activeCompositeId,
                            out pathEntities,
                            out pathComposites);
                    }
                }
                entitySelected = built;
                break;
            case PreviewVisibilitySettings.DeepSelectModeKind.DeepSelect:
            {
                deepSelectDepth = ResolveProgressiveDeepSelectDepth(target, activeCompositeId, hitNode);
                if (deepSelectDepth > 0)
                {
                    built = TryPickDeepSelectViaAlias(
                        target,
                        activeCompositeId,
                        commands,
                        deepSelectDepth,
                        out pathEntities,
                        out pathComposites,
                        out createdNewAlias);
                }

                if (!built)
                {
                    if (deepSelectDepth > 0)
                        ResetProgressiveDeepSelectState();

                    built = LevelViewerPick.TryBuildActiveCompositeSelectionPath(
                        target,
                        activeCompositeId,
                        out pathEntities,
                        out pathComposites);
                }

                entitySelected = built;
                break;
            }
            default:
                built = LevelViewerPick.TryBuildActiveCompositeSelectionPath(
                    target,
                    activeCompositeId,
                    out pathEntities,
                    out pathComposites);
                entitySelected = true;
                break;
        }

        if (!built)
            return;

        if (PreviewVisibilitySettings.DeepSelectMode != PreviewVisibilitySettings.DeepSelectModeKind.None
            && !PreviewVisibilitySettings.InstancePathsEqual(
                PreviewVisibilitySettings.CompositeFocusInstancePath,
                PreviewVisibilitySettings.ActiveInstanceEntityPath))
        {
            // LMB only selects aliases; grey-out follows OpenCAGE drill scope (Ctrl+MMB / hierarchy).
            PreviewVisibilitySettings.ResetCompositeFocusToActiveInstancePath();
            MarkCompositeFocusDirty();
        }

        /* What the click did to the selection. A plain click replaces it; ctrl and shift fold the
           entity just picked - a deep-select alias included, since that alias lives in the composite
           on screen alongside everything else selected - into the selection that is already there. */
        uint pickedEntityId = entitySelected && pathEntities.Count > 0 ? pathEntities[pathEntities.Count - 1] : 0;
        List<uint> selectionEntities = null;
        if (change != SelectionChange.Replace && pickedEntityId != 0)
        {
            /* Clicking the same thing again in progressive deep select goes a level deeper into it.
               That is the same entity being selected further in, not another one, so it takes the
               place of what it drilled from rather than joining it. */
            bool wentDeeper = deepSelectDepth > 0;
            if (!TryCombineWithCurrentSelection(pathEntities, pathComposites, change, wentDeeper, out selectionEntities))
            {
                //Shift-clicked the last selected entity: nothing is selected any more
                TryClearEntitySelection();
                return;
            }

            //Whatever leads the selection is what the path has to name
            if (selectionEntities != null)
            {
                pathEntities = new List<uint>(pathEntities);
                pathEntities[pathEntities.Count - 1] = selectionEntities[0];
            }
        }

        ApplyLocalSelection(pathEntities, pathComposites, entitySelected, selectionEntities);
        ApplySelectionNowAndCleanupEphemeralAlias(pathEntities, pathComposites, entitySelected);
        UpdateEphemeralDeepSelectAliasTracking(pathEntities, pathComposites, entitySelected);

        // New alias: selection path is bundled into ENTITY_ADDED so OpenCAGE can add+select atomically.
        if (createdNewAlias)
        {
            uint ownerCompositeId = pathComposites[pathComposites.Count - 1];
            uint aliasEntityId = pickedEntityId;
            LevelViewerPick.TryBuildAliasSelectionPath(
                target,
                ownerCompositeId,
                aliasEntityId,
                GetSyncedPathCompositesSnapshot(),
                out pathEntities,
                out pathComposites);

            Composite ownerComposite = commands.GetComposite(new ShortGuid(ownerCompositeId));
            AliasEntity alias = ownerComposite?.GetEntityByID(new ShortGuid(aliasEntityId)) as AliasEntity;
            if (alias != null)
                _ = SendNewAliasToEditorAsync(ownerComposite, alias, pathEntities, pathComposites, entitySelected, selectionEntities);

            return;
        }

        SendSelectionToEditorWithPendingEphemeralDelete(pathEntities, pathComposites, entitySelected, selectionEntities);
    }

    /// <summary>
    /// A right click is about to open the context menu here. What it lands on is selected first, the way a
    /// click would select it - unless it is part of the selection already, which the menu then acts on as a
    /// whole. A right click on nothing leaves the selection as it is.
    /// </summary>
    public void SelectForContextMenuAtScreen(Camera3D camera, Vector2 screenPosition)
    {
        if (_scene == null || camera == null || !_scene.Content.Loaded)
            return;

        if (!_scene.TryPickSelectionTarget(camera, screenPosition, out _, out Node3D hitEntityNode)
            || hitEntityNode == null)
        {
            return;
        }

        //A selected node is what its entity draws as (an alias's is what it points at), so geometry under one is part of it
        List<Node3D> selected = new List<Node3D>();
        _scene.GetSelectedEntities(selected, null);
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] == hitEntityNode || selected[i].IsAncestorOf(hitEntityNode))
                return;
        }

        TryPickSelectAtScreen(camera, screenPosition, SelectionChange.Replace);
    }

    /* Fold the entity a ctrl- or shift-click landed on into the selection already there. False when
       nothing would be left selected. The selection that comes back leads with the entity the rest of
       the viewer should follow - the one just clicked, or, if that one was clicked back out, whatever
       is now first. A pick somewhere the current selection can't live (another composite, or a
       different way in to this one) simply replaces it, as an ordinary click would. */
    private bool TryCombineWithCurrentSelection(
        List<uint> pathEntities,
        List<uint> pathComposites,
        SelectionChange change,
        bool replacesLeader,
        out List<uint> selectionEntities)
    {
        uint pickedEntityId = pathEntities[pathEntities.Count - 1];
        selectionEntities = null;

        List<uint> selection;
        List<uint> currentPathEntities;
        List<uint> currentPathComposites;
        bool entitySelected;
        uint currentEntity;
        lock (_lock)
        {
            selection = new List<uint>(_selectionEntities);
            currentPathEntities = _pathEntities;
            currentPathComposites = _pathComposites;
            entitySelected = _entitySelected;
            currentEntity = _currentEntity;
        }

        if (!entitySelected || currentEntity == 0
            || !SelectionPathsShareParent(currentPathEntities, currentPathComposites, pathEntities, pathComposites))
        {
            return true; //nothing to join: the pick stands on its own
        }

        if (selection.Count == 0)
            selection.Add(currentEntity);

        //A deeper look at the entity that is leading the selection stands in for it
        if (replacesLeader && selection.Count > 0)
            selection.RemoveAt(0);

        if (!replacesLeader && change == SelectionChange.Toggle && selection.Contains(pickedEntityId))
        {
            selection.Remove(pickedEntityId);
        }
        else
        {
            //Whatever was clicked last leads the selection, so the gizmo and the inspector follow it
            selection.Remove(pickedEntityId);
            selection.Insert(0, pickedEntityId);
        }

        if (selection.Count == 0)
            return false;

        selectionEntities = selection;
        return true;
    }

    /* Two selection paths can hold entities selected together when they name the same composite and
       the same way in to it - only the entity on the end differs. */
    private static bool SelectionPathsShareParent(
        List<uint> currentPathEntities,
        List<uint> currentPathComposites,
        List<uint> pathEntities,
        List<uint> pathComposites)
    {
        if (currentPathEntities == null || pathEntities == null
            || currentPathComposites == null || pathComposites == null
            || currentPathEntities.Count == 0 || pathEntities.Count == 0
            || currentPathEntities.Count != pathEntities.Count
            || !PathsEqual(currentPathComposites, pathComposites))
        {
            return false;
        }

        for (int i = 0; i < pathEntities.Count - 1; i++)
            if (currentPathEntities[i] != pathEntities[i])
                return false;

        return true;
    }

    /* How many aliases one box may make in advanced deep select. Each is an entity added to the
       composite on screen, on the OpenCAGE side too, which also deletes it again once the selection
       moves on. Measured on Torrens' environment: this side makes them at about 2 ms each (a box of
       987 took 1.9 s), OpenCAGE adds them at 3-5 ms each (5 s for 987, most of it the list and the
       inspector taking up the selection) and lets a whole box go in under a second however big it
       was, since it judges, deletes and tells this side about the set in one pass. A box over a whole
       level would still make thousands, so there is a limit; the ones nearest the middle of the box
       get them, and entities past the limit that already have an alias are still taken. */
    private const int MaxNewAliasesPerBox = 1024;

    /// <summary>
    /// Select what a box drawn in the viewport holds (<see cref="LevelViewerBoxSelect"/> decides what
    /// that is). Each entity in it is picked the way a click on it would be, deep-select aliases and all,
    /// and together they become the selection ctrl-clicking them one by one would have left: a plain box
    /// replaces the selection, a ctrl-box adds to it and a shift-box toggles each entity it holds.
    /// </summary>
    public void TryBoxSelectAtScreen(Camera3D camera, Rect2 box, SelectionChange change = SelectionChange.Replace)
    {
        if (_scene == null || camera == null || !_scene.Content.Loaded)
            return;

        uint activeCompositeId = PreviewVisibilitySettings.ActiveCompositeId;
        if (activeCompositeId == 0 && _pathComposites != null && _pathComposites.Count > 0)
            activeCompositeId = _pathComposites[_pathComposites.Count - 1];

        //Everything in a box is picked for the first time, as a new click would be, so progressive deep select starts over
        ResetProgressiveDeepSelectState();

        Commands commands = _scene.Content.Level.Commands;
        bool viaAliases = PreviewVisibilitySettings.DeepSelectMode == PreviewVisibilitySettings.DeepSelectModeKind.AdvancedDeepSelect;
        ulong startedUsec = Time.GetTicksUsec();
        List<LevelViewerBoxSelect.Hit> hits = new List<LevelViewerBoxSelect.Hit>();
        LevelViewerBoxSelect.CollectHits(_scene, camera, box, activeCompositeId, viaAliases, hits, out int ownerCount);

        /* Where each would be selected, worked out before any alias is made. Entities are only selected
           together under one parent path, and nothing should be made for an entity that is then left
           out. That is nearly always all of them; were the composite on screen in several places at
           once, the place with the most of the box in it wins, and the nearest the middle on a tie. */
        uint[] instancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath ?? Array.Empty<uint>();
        List<uint> syncedComposites = GetSyncedPathCompositesSnapshot();
        bool[] nested = new bool[hits.Count];
        Dictionary<string, List<int>> groups = new Dictionary<string, List<int>>();
        for (int i = 0; i < hits.Count; i++)
        {
            nested[i] = viaAliases
                && LevelViewerPick.GetDeepSelectMaxDepth(hits[i].Target, activeCompositeId, instancePath, commands) > 0;

            List<uint> pathEntitiesAt;
            List<uint> pathCompositesAt;
            bool built = nested[i]
                ? LevelViewerPick.TryBuildAliasSelectionPath(
                    hits[i].Target, activeCompositeId, uint.MaxValue, syncedComposites, out pathEntitiesAt, out pathCompositesAt)
                : LevelViewerPick.TryBuildActiveCompositeSelectionPath(
                    hits[i].Target, activeCompositeId, out pathEntitiesAt, out pathCompositesAt);
            if (!built)
                continue;

            string parent = string.Join(",", pathEntitiesAt.Take(pathEntitiesAt.Count - 1)) + "|" + string.Join(",", pathCompositesAt);
            if (!groups.TryGetValue(parent, out List<int> members))
            {
                members = new List<int>();
                groups.Add(parent, members);
            }
            members.Add(i);
        }

        //Hits come nearest the middle first, so a group's first member says how near the middle it reaches
        List<int> winningGroup = null;
        foreach (List<int> members in groups.Values)
        {
            if (winningGroup == null || members.Count > winningGroup.Count
                || (members.Count == winningGroup.Count && members[0] < winningGroup[0]))
            {
                winningGroup = members;
            }
        }

        //Now the real paths, making the aliases the entities that need one don't have yet
        Composite activeComposite = commands.GetComposite(new ShortGuid(activeCompositeId));
        List<uint> leaderPathEntities = null;
        List<uint> leaderPathComposites = null;
        List<uint> boxEntities = new List<uint>();
        HashSet<uint> boxEntitySet = new HashSet<uint>();
        List<AliasEntity> newAliases = new List<AliasEntity>();
        int overAliasLimit = 0;
        if (winningGroup != null)
        {
            foreach (int i in winningGroup)
            {
                List<uint> pathEntitiesAt;
                List<uint> pathCompositesAt;
                bool built;
                if (nested[i])
                {
                    bool mayCreate = newAliases.Count < MaxNewAliasesPerBox;
                    built = TryPickDeepSelectViaAlias(
                        hits[i].Target,
                        activeCompositeId,
                        commands,
                        deepSelectDepth: 0,
                        out pathEntitiesAt,
                        out pathCompositesAt,
                        out bool createdNewAlias,
                        allowCreate: mayCreate);
                    if (!built && !mayCreate)
                        overAliasLimit++;
                    if (built && createdNewAlias
                        && activeComposite?.GetEntityByID(new ShortGuid(pathEntitiesAt[pathEntitiesAt.Count - 1])) is AliasEntity alias)
                    {
                        newAliases.Add(alias);
                    }
                }
                else
                {
                    built = LevelViewerPick.TryBuildActiveCompositeSelectionPath(
                        hits[i].Target, activeCompositeId, out pathEntitiesAt, out pathCompositesAt);
                }

                if (!built || !boxEntitySet.Add(pathEntitiesAt[pathEntitiesAt.Count - 1]))
                    continue;

                boxEntities.Add(pathEntitiesAt[pathEntitiesAt.Count - 1]);
                if (leaderPathEntities == null)
                {
                    leaderPathEntities = pathEntitiesAt;
                    leaderPathComposites = pathCompositesAt;
                }
            }
        }

        ViewerLog.Print("Box select: " + boxEntities.Count + " entities in the box (" + ownerCount + " pick owners looked at"
            + (viaAliases ? ", " + newAliases.Count + " aliases made" + (overAliasLimit > 0 ? ", " + overAliasLimit + " left out over the limit of " + MaxNewAliasesPerBox : "") : "")
            + ") in " + ((Time.GetTicksUsec() - startedUsec) / 1000.0).ToString("0.0") + " ms");

        if (boxEntities.Count == 0)
        {
            //A plain box round nothing clears the selection, as a plain click on nothing does; ctrl and shift leave it be
            if (change == SelectionChange.Replace)
                TryClearEntitySelection();
            return;
        }

        List<uint> pathEntities = new List<uint>(leaderPathEntities);
        List<uint> pathComposites = new List<uint>(leaderPathComposites);
        List<uint> selectionEntities = boxEntities;
        if (change != SelectionChange.Replace
            && !TryCombineBoxWithCurrentSelection(pathEntities, pathComposites, boxEntities, change, out selectionEntities))
        {
            //Shift-boxed everything that was selected: nothing is any more
            TryClearEntitySelection();
            return;
        }

        //Whatever leads the selection is what the path has to name
        pathEntities[pathEntities.Count - 1] = selectionEntities[0];

        if (PreviewVisibilitySettings.DeepSelectMode != PreviewVisibilitySettings.DeepSelectModeKind.None
            && !PreviewVisibilitySettings.InstancePathsEqual(
                PreviewVisibilitySettings.CompositeFocusInstancePath,
                PreviewVisibilitySettings.ActiveInstanceEntityPath))
        {
            //As for a click: the grey-out follows OpenCAGE's drill scope, not the aliases a pick makes
            PreviewVisibilitySettings.ResetCompositeFocusToActiveInstancePath();
            MarkCompositeFocusDirty();
        }

        ApplyLocalSelection(pathEntities, pathComposites, true, selectionEntities);
        ApplySelectionNowAndCleanupEphemeralAlias(pathEntities, pathComposites, true);
        UpdateEphemeralDeepSelectAliasTracking(pathComposites, selectionEntities);

        //New aliases: the selection rides along with their ENTITY_ADDED, so OpenCAGE adds and selects them together
        if (newAliases.Count > 0 && activeComposite != null)
        {
            _ = SendNewAliasesToEditorAsync(activeComposite, newAliases, pathEntities, pathComposites, selectionEntities);
            return;
        }

        SendSelectionToEditorWithPendingEphemeralDelete(pathEntities, pathComposites, true, selectionEntities);
    }

    /* A ctrl- or shift-box's entities folded into the selection already there, the way ctrl- or
       shift-clicking each in turn would have: ctrl adds every one, shift takes out the ones already
       selected and adds the rest. What already led the selection keeps leading it while it is still
       in it, so the gizmo and the inspector don't jump to something in the box. False when nothing
       would be left selected. A box somewhere the current selection can't live simply replaces it,
       as a click there would. */
    private bool TryCombineBoxWithCurrentSelection(
        List<uint> pathEntities,
        List<uint> pathComposites,
        List<uint> boxEntities,
        SelectionChange change,
        out List<uint> selectionEntities)
    {
        selectionEntities = boxEntities;

        List<uint> selection;
        List<uint> currentPathEntities;
        List<uint> currentPathComposites;
        bool entitySelected;
        uint currentEntity;
        lock (_lock)
        {
            selection = new List<uint>(_selectionEntities);
            currentPathEntities = _pathEntities;
            currentPathComposites = _pathComposites;
            entitySelected = _entitySelected;
            currentEntity = _currentEntity;
        }

        if (!entitySelected || currentEntity == 0
            || !SelectionPathsShareParent(currentPathEntities, currentPathComposites, pathEntities, pathComposites))
        {
            return boxEntities.Count > 0; //nothing to join: the box stands on its own
        }

        if (selection.Count == 0)
            selection.Add(currentEntity);

        HashSet<uint> selected = new HashSet<uint>(selection);
        HashSet<uint> toggledOut = new HashSet<uint>();
        for (int i = 0; i < boxEntities.Count; i++)
        {
            uint entityId = boxEntities[i];
            if (selected.Contains(entityId))
            {
                if (change == SelectionChange.Toggle)
                    toggledOut.Add(entityId);
                continue;
            }

            selected.Add(entityId);
            selection.Add(entityId);
        }

        if (toggledOut.Count > 0)
            selection.RemoveAll(toggledOut.Contains);

        if (selection.Count == 0)
            return false;

        selectionEntities = selection;
        return true;
    }

    public void TryPickDrillIntoCompositeAtScreen(Camera3D camera, Vector2 screenPosition)
    {
        if (!TryBuildDrillPathAtScreen(camera, screenPosition, out LevelViewerPick.SelectionTarget target,
                out List<uint> pathEntities, out List<uint> pathComposites))
        {
            return;
        }

        Commands commands = _scene.Content.Level.Commands;
        bool entitySelected = false;
        if (PreviewVisibilitySettings.DeepSelectMode != PreviewVisibilitySettings.DeepSelectModeKind.None)
        {
            LevelViewerPick.SelectionTarget preserveTarget = target;
            if (PreviewVisibilitySettings.DeepSelectMode == PreviewVisibilitySettings.DeepSelectModeKind.DeepSelect
                && _progressiveDeepSelectEntityIds != null
                && _progressiveDeepSelectCompositeIds != null
                && _progressiveDeepSelectEntityIds.Count > 0)
            {
                preserveTarget = new LevelViewerPick.SelectionTarget(
                    _progressiveDeepSelectEntityIds,
                    _progressiveDeepSelectCompositeIds,
                    _progressiveDeepSelectLeafId);
            }

            TryMergePreservedSelectionIntoDrillPath(
                pathEntities,
                pathComposites,
                preserveTarget,
                commands,
                out pathEntities,
                out pathComposites,
                out entitySelected);
        }

        if (PreviewVisibilitySettings.DeepSelectMode == PreviewVisibilitySettings.DeepSelectModeKind.DeepSelect)
            ResetProgressiveDeepSelectState();

        UpdateCompositeFocusForDrillPath(pathEntities, pathComposites, entitySelected);
        ApplyLocalSelection(pathEntities, pathComposites, entitySelected);
        SendSelectionToEditorWithPendingEphemeralDelete(pathEntities, pathComposites, entitySelected);
        ApplySelectionNowAndCleanupEphemeralAlias(pathEntities, pathComposites, entitySelected);
        ApplyCompositeFocusNow();
    }

    /// <summary>Whether a Ctrl+middle click here would step into a composite instance - the context menu's Step Into Composite.</summary>
    public bool CanDrillIntoCompositeAtScreen(Camera3D camera, Vector2 screenPosition)
    {
        return TryBuildDrillPathAtScreen(camera, screenPosition, out _, out _, out _);
    }

    /* Where a Ctrl+middle click here would step in to, worked out without changing anything. */
    private bool TryBuildDrillPathAtScreen(
        Camera3D camera,
        Vector2 screenPosition,
        out LevelViewerPick.SelectionTarget target,
        out List<uint> pathEntities,
        out List<uint> pathComposites)
    {
        target = default;
        pathEntities = null;
        pathComposites = null;
        if (_scene == null || camera == null || !_scene.Content.Loaded)
            return false;

        if (!_scene.TryPickSelectionTarget(camera, screenPosition, out target))
            return false;

        uint activeCompositeId = PreviewVisibilitySettings.ActiveCompositeId;
        if (activeCompositeId == 0 && _pathComposites != null && _pathComposites.Count > 0)
            activeCompositeId = _pathComposites[_pathComposites.Count - 1];

        Commands commands = _scene.Content.Level.Commands;
        bool built = false;

        switch (PreviewVisibilitySettings.DeepSelectMode)
        {
            case PreviewVisibilitySettings.DeepSelectModeKind.AdvancedDeepSelect:
                built = LevelViewerPick.TryBuildDeepDrillPath(
                    target,
                    commands,
                    out pathEntities,
                    out pathComposites);
                break;
            case PreviewVisibilitySettings.DeepSelectModeKind.DeepSelect:
            {
                uint[] instancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath ?? Array.Empty<uint>();
                LevelViewerPick.SelectionTarget drillTarget = ResolveProgressiveDeepSelectDrillTarget(
                    target,
                    activeCompositeId,
                    out int drillDepth);
                if (drillDepth > 0)
                {
                    built = LevelViewerPick.TryBuildProgressiveDeepDrillPath(
                        drillTarget,
                        activeCompositeId,
                        instancePath,
                        drillDepth,
                        commands,
                        out pathEntities,
                        out pathComposites);
                }

                if (!built)
                {
                    built = LevelViewerPick.TryBuildCompositeDrillPath(
                        target,
                        activeCompositeId,
                        commands,
                        out pathEntities,
                        out pathComposites);
                }

                break;
            }
            default:
                built = LevelViewerPick.TryBuildCompositeDrillPath(
                    target,
                    activeCompositeId,
                    commands,
                    out pathEntities,
                    out pathComposites);
                break;
        }

        return built;
    }

    private bool TryMergePreservedSelectionIntoDrillPath(
        List<uint> drillPathEntities,
        List<uint> drillPathComposites,
        LevelViewerPick.SelectionTarget pickTarget,
        Commands commands,
        out List<uint> pathEntities,
        out List<uint> pathComposites,
        out bool entitySelected)
    {
        pathEntities = drillPathEntities;
        pathComposites = drillPathComposites;
        entitySelected = false;

        if (commands == null
            || drillPathEntities == null
            || drillPathComposites == null
            || drillPathEntities.Count == 0
            || drillPathComposites.Count != drillPathEntities.Count + 1)
        {
            return false;
        }

        uint selectedEntityId;
        uint ownerCompositeId;
        bool hadSelection;
        lock (_lock)
        {
            hadSelection = _entitySelected;
            selectedEntityId = _currentEntity;
            ownerCompositeId = _pathComposites != null && _pathComposites.Count > 0
                ? _pathComposites[_pathComposites.Count - 1]
                : 0;
        }

        if (!hadSelection || selectedEntityId == 0)
            return false;

        uint enteredCompositeId = drillPathComposites[drillPathComposites.Count - 1];
        uint preserveEntityId = ResolvePreservedEntityForDrill(
            selectedEntityId,
            ownerCompositeId,
            enteredCompositeId,
            pickTarget,
            commands);
        if (preserveEntityId == 0)
            return false;

        pathEntities = new List<uint>(drillPathEntities);
        pathEntities.Add(preserveEntityId);
        pathComposites = new List<uint>(drillPathComposites);
        entitySelected = true;
        return true;
    }

    private static uint ResolvePreservedEntityForDrill(
        uint selectedEntityId,
        uint ownerCompositeId,
        uint enteredCompositeId,
        LevelViewerPick.SelectionTarget pickTarget,
        Commands commands)
    {
        Composite enteredComposite = commands.GetComposite(new ShortGuid(enteredCompositeId));
        if (enteredComposite == null)
            return 0;

        if (ownerCompositeId != 0)
        {
            Composite ownerComposite = commands.GetComposite(new ShortGuid(ownerCompositeId));
            Entity selectedEntity = ownerComposite?.GetEntityByID(new ShortGuid(selectedEntityId));
            if (selectedEntity?.variant == EntityVariant.ALIAS)
            {
                if (ownerCompositeId == enteredCompositeId)
                    return selectedEntityId;

                AliasEntity alias = (AliasEntity)selectedEntity;
                if (alias.alias?.path != null && alias.alias.path.Length > 0)
                {
                    uint resolved = alias.alias.path[alias.alias.path.Length - 1].AsUInt32;
                    if (enteredComposite.GetEntityByID(new ShortGuid(resolved)) != null)
                        return resolved;
                }
            }
            else if (selectedEntity != null
                && enteredComposite.GetEntityByID(new ShortGuid(selectedEntityId)) != null)
            {
                return selectedEntityId;
            }
        }

        return LevelViewerPick.TryFindPreservedEntityInComposite(pickTarget, enteredCompositeId, commands);
    }

    public void ResetProgressiveDeepSelectPickState()
    {
        ResetProgressiveDeepSelectState();
    }

    public void TryClearEntitySelection()
    {
        ResetProgressiveDeepSelectState();

        if (_scene == null || !_scene.Content.Loaded)
            return;

        List<uint> pathEntities;
        List<uint> pathComposites;
        bool entitySelected;

        lock (_lock)
        {
            if (!_entitySelected || _pathComposites == null || _pathComposites.Count == 0)
            {
                TryReleaseEphemeralDeepSelectAlias();
                TrySendPendingEphemeralDeepSelectAliasRelease(null, null, false);
                return;
            }

            if (_pathEntities == null || _pathEntities.Count != _pathComposites.Count)
                return;

            pathEntities = new List<uint>(_pathEntities);
            pathEntities.RemoveAt(pathEntities.Count - 1);
            pathComposites = new List<uint>(_pathComposites);
            entitySelected = false;
        }

        ApplyLocalSelection(pathEntities, pathComposites, entitySelected);
        SendSelectionToEditorWithPendingEphemeralDelete(pathEntities, pathComposites, entitySelected);
        ApplySelectionNowAndCleanupEphemeralAlias(pathEntities, pathComposites, entitySelected);
    }

    /// <summary>The view has been stepped into a composite instance, so there is one to step back out to.</summary>
    public bool CanSelectParentComposite
    {
        get
        {
            lock (_lock)
                return _pathComposites != null && _pathComposites.Count > 1
                    && _pathEntities != null && _pathEntities.Count >= _pathComposites.Count - 1;
        }
    }

    /// <summary>
    /// Step out of the composite instance the view has been stepped into and select that instance - where
    /// pressing '-' until it leaves the composite lands (the first press only deselects what is selected in it).
    /// </summary>
    public void TrySelectParentComposite()
    {
        if (_scene == null || !_scene.Content.Loaded)
            return;

        List<uint> pathEntities;
        List<uint> pathComposites;
        lock (_lock)
        {
            if (_pathComposites == null || _pathComposites.Count < 2
                || _pathEntities == null || _pathEntities.Count < _pathComposites.Count - 1)
            {
                return;
            }

            pathComposites = new List<uint>(_pathComposites);
            pathComposites.RemoveAt(pathComposites.Count - 1);
            //The entity each composite was stepped into through; the one on the end is the instance being left
            pathEntities = _pathEntities.GetRange(0, pathComposites.Count);
        }

        ApplyLocalSelection(pathEntities, pathComposites, true);
        SendSelectionToEditorWithPendingEphemeralDelete(pathEntities, pathComposites, true);
        ApplySelectionNowAndCleanupEphemeralAlias(pathEntities, pathComposites, true);
    }

    /// <summary>Steps back one level: deselects the current entity, or pops out of a nested composite instance.</summary>
    public void TryStepBackHierarchy()
    {
        if (_scene == null || !_scene.Content.Loaded)
            return;

        List<uint> pathEntities;
        List<uint> pathComposites;
        bool entitySelected;

        lock (_lock)
        {
            if (_pathComposites == null || _pathComposites.Count == 0)
                return;

            pathComposites = new List<uint>(_pathComposites);
            pathEntities = _pathEntities != null ? new List<uint>(_pathEntities) : new List<uint>();

            if (_entitySelected && pathEntities.Count > 0 && pathEntities.Count == pathComposites.Count)
            {
                pathEntities.RemoveAt(pathEntities.Count - 1);
                entitySelected = false;
            }
            else if (pathComposites.Count > 1)
            {
                pathComposites.RemoveAt(pathComposites.Count - 1);
                entitySelected = pathEntities.Count > 0;
            }
            else
                return;
        }

        ApplyLocalSelection(pathEntities, pathComposites, entitySelected);
        SendSelectionToEditorWithPendingEphemeralDelete(pathEntities, pathComposites, entitySelected);
        ApplySelectionNowAndCleanupEphemeralAlias(pathEntities, pathComposites, entitySelected);
    }

    private void ApplyLocalSelection(List<uint> pathEntities, List<uint> pathComposites, bool entitySelected,
        List<uint> selectionEntities = null)
    {
        _localSelectionInputTick = unchecked((uint)System.Environment.TickCount);
        lock (_lock)
        {
            uint previousActiveComposite = PreviewVisibilitySettings.ActiveCompositeId;
            uint[] previousInstancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath;

            _pathEntities = pathEntities;
            _pathComposites = pathComposites;
            _compositeLoaded = _pathComposites != null && _pathComposites.Count != 0;
            _entitySelected = entitySelected;
            _currentComposite = _compositeLoaded ? _pathComposites[_pathComposites.Count - 1] : 0;
            _currentEntity = _entitySelected && _pathEntities != null && _pathEntities.Count > 0
                ? _pathEntities[_pathEntities.Count - 1]
                : 0;
            _selectionEntities = NormalizeSelectionEntities(selectionEntities, _currentEntity, _entitySelected);
            /* A pick made here knows nothing about what a TriggerSequence points at - only OpenCAGE
               resolves that. The echo of this selection comes back carrying the members. */
            _selectionEntityPaths = null;
            _forceSelectionApply = true;
            _pendingSelectionOrigin = AlienScene.SelectionOrigin.ViewportPick;

            bool preserveNavigationScope = ShouldPreserveNavigationScopeForSelection(
                pathEntities,
                pathComposites,
                entitySelected,
                previousActiveComposite,
                previousInstancePath);

            if (!preserveNavigationScope)
            {
                PreviewVisibilitySettings.SyncFromEditorPath(_pathEntities, _pathComposites, _entitySelected);
                PreviewVisibilitySettings.ActiveCompositeId = _currentComposite;
            }

            if (!preserveNavigationScope
                && (previousActiveComposite != PreviewVisibilitySettings.ActiveCompositeId
                    || !PreviewVisibilitySettings.InstancePathsEqual(
                        previousInstancePath,
                        PreviewVisibilitySettings.ActiveInstanceEntityPath)))
            {
                MarkCompositeFocusDirty();
                _scene?.ResetCompositeScopedHides();
            }
        }
    }

    private void UpdateCompositeFocusForDrillPath(
        List<uint> pathEntities,
        List<uint> pathComposites,
        bool entitySelected)
    {
        if (pathEntities == null || pathComposites == null || pathEntities.Count == 0)
            return;

        uint[] focusPath = PreviewVisibilitySettings.BuildInstanceEntityPath(
            pathEntities,
            pathComposites,
            entitySelected);
        if (PreviewVisibilitySettings.InstancePathsEqual(
                focusPath,
                PreviewVisibilitySettings.CompositeFocusInstancePath))
        {
            return;
        }

        PreviewVisibilitySettings.SetCompositeFocusInstancePath(focusPath);
        MarkCompositeFocusDirty();
    }

    /// <summary>
    /// Progressive deep-select alias picks change selection without drilling into nested composites.
    /// Keep alias highlights and composite focus tied to OpenCAGE navigation, not local alias paths.
    /// </summary>
    private static bool ShouldPreserveNavigationScopeForSelection(
        List<uint> pathEntities,
        List<uint> pathComposites,
        bool entitySelected,
        uint previousActiveComposite,
        uint[] previousInstancePath)
    {
        if (PreviewVisibilitySettings.DeepSelectMode == PreviewVisibilitySettings.DeepSelectModeKind.None)
            return false;

        if (pathComposites == null || pathComposites.Count == 0)
            return false;

        if (pathComposites[pathComposites.Count - 1] != previousActiveComposite)
            return false;

        uint[] selectionInstancePath = PreviewVisibilitySettings.BuildInstanceEntityPath(
            pathEntities,
            pathComposites,
            entitySelected);

        return PreviewVisibilitySettings.InstancePathsEqual(selectionInstancePath, previousInstancePath);
    }

    private void ApplySelectionNowAndCleanupEphemeralAlias(
        List<uint> pathEntities,
        List<uint> pathComposites,
        bool entitySelected)
    {
        ApplySelectionNow();
        TryReleaseEphemeralDeepSelectAliasIfAbandoned(
            entitySelected && pathEntities != null && pathEntities.Count > 0
                ? pathEntities[pathEntities.Count - 1]
                : 0,
            pathComposites != null && pathComposites.Count > 0
                ? pathComposites[pathComposites.Count - 1]
                : 0);
    }

    private void ApplySelectionNow()
    {
        if (_scene == null || !_scene.Content.Loaded)
            return;

        bool entitySelected;
        List<uint> pathEntities;
        List<uint> pathComposites;
        List<uint> selectionEntities;
        List<List<uint>> selectionEntityPaths;
        AlienScene.SelectionOrigin origin;

        lock (_lock)
        {
            if (!_forceSelectionApply && _currentEntityGOID == _currentEntity)
                return;

            entitySelected = _entitySelected;
            pathEntities = _pathEntities;
            pathComposites = _pathComposites;
            selectionEntities = _selectionEntities;
            selectionEntityPaths = _selectionEntityPaths;
            origin = _pendingSelectionOrigin;
            _pendingSelectionOrigin = AlienScene.SelectionOrigin.Remote;
            _currentEntityGOID = _currentEntity;
            _forceSelectionApply = false;
        }

        _scene.SelectEntity(pathEntities, pathComposites, entitySelected, selectionEntities, origin, selectionEntityPaths);
    }

    /* A selection set as the rest of this side wants it: the selected entity first, no repeats, and
       empty unless there is really more than one thing selected. */
    private static List<uint> NormalizeSelectionEntities(List<uint> selectionEntities, uint primary, bool entitySelected)
    {
        List<uint> normalized = new List<uint>();
        if (!entitySelected || primary == 0 || selectionEntities == null || selectionEntities.Count < 2)
            return normalized;

        normalized.Add(primary);
        //What is in it already, looked up rather than searched for: a box round thousands of entities searched the list per entity
        HashSet<uint> added = new HashSet<uint>() { primary };
        for (int i = 0; i < selectionEntities.Count; i++)
        {
            uint entityId = selectionEntities[i];
            if (entityId != 0 && added.Add(entityId))
                normalized.Add(entityId);
        }

        return normalized.Count > 1 ? normalized : new List<uint>();
    }

    private static bool PathListsEqual(List<List<uint>> left, List<List<uint>> right)
    {
        if (ReferenceEquals(left, right))
            return true;

        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;

        for (int i = 0; i < leftCount; i++)
        {
            if (!PathsEqual(left[i], right[i]))
                return false;
        }

        return true;
    }

    private static bool PathsEqual(IReadOnlyList<uint> left, IReadOnlyList<uint> right)
    {
        if (ReferenceEquals(left, right))
            return true;

        if (left == null || right == null)
            return left == right;

        if (left.Count != right.Count)
            return false;

        for (int i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
                return false;
        }

        return true;
    }

    private void SendSelectionToEditor(List<uint> pathEntities, List<uint> pathComposites, bool entitySelected,
        List<uint> selectionEntities = null)
    {
        if (pathComposites == null || pathComposites.Count == 0)
            return;

        Packet packet = BuildSelectionPacket(pathEntities, pathComposites, entitySelected, selectionEntities);
        if (entitySelected && pathEntities != null && pathEntities.Count > 0)
            TryFillEntityMetadata(packet);

        SendMessage(packet);
        ScheduleEmbeddedInputFocusRestore();
    }

    private void SendSelectionToEditorWithPendingEphemeralDelete(
        List<uint> pathEntities,
        List<uint> pathComposites,
        bool entitySelected,
        List<uint> selectionEntities = null)
    {
        bool canBundleSelection = entitySelected
            && pathEntities != null
            && pathEntities.Count > 0
            && pathComposites != null
            && pathComposites.Count == pathEntities.Count;

        //Before the count is looked at: a release kept back here leaves the selection to go on its own
        KeepPendingEphemeralDeepSelectReleasesStillSelected();
        if (_pendingEphemeralDeepSelectReleases.Count != 0)
        {
            SendPendingEphemeralDeepSelectAliasRelease(
                pathEntities,
                pathComposites,
                canBundleSelection,
                selectionEntities);

            if (canBundleSelection)
                return;
        }

        SendSelectionToEditor(pathEntities, pathComposites, entitySelected, selectionEntities);
    }

    private void SendPendingEphemeralDeepSelectAliasRelease(
        List<uint> selectionPathEntities,
        List<uint> selectionPathComposites,
        bool includeSelection,
        List<uint> selectionEntities = null)
    {
        KeepPendingEphemeralDeepSelectReleasesStillSelected();
        if (_pendingEphemeralDeepSelectReleases.Count == 0)
            return;

        List<(uint Composite, uint Entity)> releases = new List<(uint, uint)>(_pendingEphemeralDeepSelectReleases);
        ClearPendingEphemeralDeepSelectRelease();

        /* One packet per composite the aliases were made in (one composite, nearly always), carrying every
           alias let go of in it: a box's worth abandoned together is judged and deleted as one set on the
           other side, where a packet per alias had it walk the level's saved flowgraph layouts once per alias. */
        List<uint> composites = new List<uint>();
        Dictionary<uint, List<uint>> entitiesByComposite = new Dictionary<uint, List<uint>>();
        for (int i = 0; i < releases.Count; i++)
        {
            if (!entitiesByComposite.TryGetValue(releases[i].Composite, out List<uint> entities))
            {
                entities = new List<uint>();
                entitiesByComposite.Add(releases[i].Composite, entities);
                composites.Add(releases[i].Composite);
            }
            if (!entities.Contains(releases[i].Entity))
                entities.Add(releases[i].Entity);
        }

        for (int i = 0; i < composites.Count; i++)
        {
            List<uint> entities = entitiesByComposite[composites[i]];
            Packet packet = new Packet(PacketEvent.ENTITY_ALIAS_RELEASED)
            {
                composite = composites[i],
                entity = entities[0],
                entity_variant = EntityVariant.ALIAS,
                batch_entities = new List<uint>(entities),
            };

            /* Remembered so the ENTITY_DELETED that may answer is taken as just that. An alias OpenCAGE keeps
             * never answers, and its id stays here until the level is reloaded; the one cost is that a later
             * deletion of it from OpenCAGE's side would also be read as an answer, its path left unapplied until
             * the packet after. */
            lock (_lock)
            {
                for (int j = 0; j < entities.Count; j++)
                    _releasedEphemeralAliases.Add(entities[j]);
            }

            //The selection that replaced them rides along with the last, so OpenCAGE applies it in one step
            if (includeSelection
                && i == composites.Count - 1
                && selectionPathEntities != null
                && selectionPathComposites != null
                && selectionPathEntities.Count > 0
                && selectionPathEntities.Count == selectionPathComposites.Count)
            {
                packet.path_entities = new List<uint>(selectionPathEntities);
                packet.path_composites = new List<uint>(selectionPathComposites);
                if (selectionEntities != null && selectionEntities.Count > 1)
                    packet.selection_entities = new List<uint>(selectionEntities);
            }

            SendMessage(packet);
        }
    }

    private bool TrySendPendingEphemeralDeepSelectAliasRelease(
        List<uint> selectionPathEntities,
        List<uint> selectionPathComposites,
        bool includeSelection,
        List<uint> selectionEntities = null)
    {
        if (_pendingEphemeralDeepSelectReleases.Count == 0)
            return false;

        SendPendingEphemeralDeepSelectAliasRelease(
            selectionPathEntities,
            selectionPathComposites,
            includeSelection,
            selectionEntities);
        return true;
    }

    private void ClearPendingEphemeralDeepSelectRelease()
    {
        _pendingEphemeralDeepSelectReleases.Clear();
    }

    /* An alias let go of but selected again before the release went is in use again, so it goes back to being
       tracked rather than offered back. A part picked, deselected (the release waits for the next selection) and
       picked again finds the alias it made the first time; sent, the release carried the very selection that named
       it, OpenCAGE deleted what it had just selected, and its inspector clearing reached this side as nothing
       selected - the click blinked and ended with nothing (issue 724). */
    private void KeepPendingEphemeralDeepSelectReleasesStillSelected()
    {
        if (_pendingEphemeralDeepSelectReleases.Count == 0)
            return;

        lock (_lock)
        {
            if (!_entitySelected)
                return;

            for (int i = _pendingEphemeralDeepSelectReleases.Count - 1; i >= 0; i--)
            {
                (uint compositeId, uint entityId) = _pendingEphemeralDeepSelectReleases[i];
                if (!IsInCurrentSelection(compositeId, entityId, _currentEntity, _currentComposite))
                    continue;

                _pendingEphemeralDeepSelectReleases.RemoveAt(i);
                TrackEphemeralDeepSelectAlias(compositeId, entityId);
            }
        }
    }

    private void RemoveDeletedEntity(Packet packet)
    {
        lock (_lock)
        {
            Composite composite = _scene.Content.Level?.Commands.Entries.FirstOrDefault(o => o.shortGUID.AsUInt32 == packet.composite);

            //One entity, or the set a batch deletion carries (`entity` is among them)
            List<uint> ids = packet.batch_entities != null && packet.batch_entities.Count > 0
                ? packet.batch_entities
                : new List<uint>() { packet.entity };
            for (int i = 0; i < ids.Count; i++)
            {
                /* An alias made here waits in this set for OpenCAGE's echo of its ENTITY_ADDED, which OpenCAGE never
                   sends for a viewer-made alias - so once it was deleted, undoing the delete (a genuine ENTITY_ADDED
                   for the same id) was swallowed as that echo and the alias never came back on screen. Gone is gone. */
                _viewerOriginatedEntityAdds.Remove(ids[i]);

                if (composite != null)
                {
                    ShortGuid entityId = new ShortGuid(ids[i]);
                    Entity removedEntity = composite.GetEntityByID(entityId);
                    if (removedEntity?.childLinks != null && removedEntity.childLinks.Count != 0)
                        _linksOfRemoved[(packet.composite, ids[i])] = removedEntity.childLinks;
                    _scene.ForgetModelReferenceOverrideMaterials(removedEntity);
                    ModelReferenceMaterialMapping.NoteEntityRemoved(_scene.Content.Level?.Commands, composite, removedEntity);
                    //By what the entity is here; the packet says only what its first one is
                    switch (removedEntity?.variant ?? packet.entity_variant)
                    {
                        case EntityVariant.FUNCTION:
                            composite.RemoveFunction(entityId);
                            break;
                        case EntityVariant.ALIAS:
                            composite.RemoveAlias(entityId);
                            break;
                        case EntityVariant.VARIABLE:
                            composite.RemoveVariable(entityId);
                            break;
                        case EntityVariant.PROXY:
                            composite.RemoveProxy(entityId);
                            break;
                    }
                }

                ClearEphemeralDeepSelectAliasTrackingIfMatch(packet.composite, ids[i]);
                //Inside a scene batch the rebuild at its end covers the scene, as for adds
                if (InSceneBatch)
                    _sceneBatchTouched = true;
                else
                    _entityOps.Enqueue(new EntityOp() { Add = false, Composite = new ShortGuid(packet.composite), Entity = new ShortGuid(ids[i]) });
            }
        }
    }

    private void TryFillEntityMetadata(Packet packet)
    {
        if (_scene?.Content?.Level == null || packet.entity == 0)
            return;

        Composite composite = _scene.Content.Level.Commands.GetComposite(new ShortGuid(packet.composite));
        Entity entity = composite?.GetEntityByID(new ShortGuid(packet.entity));
        if (entity == null)
            return;

        packet.entity_variant = entity.variant;
        if (entity.variant == EntityVariant.FUNCTION)
            packet.entity_function = ((FunctionEntity)entity).function.AsUInt32;
    }

    // -------------------------------------------------------------------------
    //  Transform gizmo outbound sync
    // -------------------------------------------------------------------------

    private void OnGizmoDragCommitted(Node3D target)
    {
        if (target != null && GodotObject.IsInstanceValid(target))
            LevelViewerPick.InvalidatePickBounds(target);

        ViewerLog.Print("[DragDiag] commit | entity=" + (target?.Name ?? "?")
            + " | pos=" + (target?.Position.ToString() ?? "?"));
    }

    /* The path the gizmo's target at <paramref name="targetIndex"/> (its place in the selection) is addressed by:
       everything selected together shares the selected entity's path, so each one's path is that path with its own id
       on the end. False with nothing selected, or nothing to address that target by. */
    private bool TryGizmoTargetPath(int targetIndex, out List<uint> pathEntities, out List<uint> pathComposites)
    {
        bool entitySelected;
        List<uint> gizmoTargetEntityIds;
        lock (_lock)
        {
            pathEntities   = _pathEntities;
            pathComposites = _pathComposites;
            entitySelected = _entitySelected;
            gizmoTargetEntityIds = _gizmoTargetEntityIds;
        }

        if (!entitySelected || pathEntities == null || pathEntities.Count == 0 || pathComposites == null || pathComposites.Count == 0)
            return false;

        uint movedEntityId = gizmoTargetEntityIds != null && targetIndex >= 0 && targetIndex < gizmoTargetEntityIds.Count
            ? gizmoTargetEntityIds[targetIndex]
            : 0;
        if (movedEntityId != 0 && movedEntityId != pathEntities[pathEntities.Count - 1])
        {
            pathEntities = new List<uint>(pathEntities);
            pathEntities[pathEntities.Count - 1] = movedEntityId;
        }
        else if (movedEntityId == 0 && targetIndex != 0)
        {
            return false; //nothing to address it by
        }
        return true;
    }

    /* A drag still under way has moved this target: OpenCAGE is told where it is now (transform_preview 1), to follow in
       the inspector and Live Link. Nothing changes on this side - the drag's own edit does that when it is let go. Not
       for a spline point (its working copy is the spline editor's), nor in Animation Mode (the drag becomes a keyframe). */
    private void OnGizmoTransformPreview(int targetIndex, Vector3 godotPos, Vector3 godotRotDeg, uint gesture)
    {
        if (SplineEdit.Active || AnimationPreview.Active)
            return;
        if (TryGizmoTargetPath(targetIndex, out List<uint> pathEntities, out List<uint> pathComposites))
            SendEntityTransform(godotPos, godotRotDeg, pathEntities, pathComposites, gesture, 1);
    }

    /* The drag made no edit to that target after all: OpenCAGE puts back what the level holds (transform_preview 2) */
    private void OnGizmoTransformPreviewEnded(int targetIndex, uint gesture)
    {
        if (SplineEdit.Active || AnimationPreview.Active)
            return;
        if (TryGizmoTargetPath(targetIndex, out List<uint> pathEntities, out List<uint> pathComposites))
            SendEntityTransform(Vector3.Zero, Vector3.Zero, pathEntities, pathComposites, gesture, 2);
    }

    /* One of the gizmo's targets finished being dragged. <paramref name="targetIndex"/> is its place
       in the selection, which names the entity: everything selected together shares the selected
       entity's path, so each one's path is that path with its own id on the end. <paramref name="gesture"/>
       is the gesture's (a drag, a floor snap) and the same on every target's packet, which is what makes
       it one undo step over there. */
    private void OnGizmoTransformChanged(int targetIndex, Vector3 godotPos, Vector3 godotRotDeg, uint gesture)
    {
        /* Editing a spline in the viewport: the gizmo was on one of its points. The point goes to the spline editor's
           working copy - nothing is written to the entity, here or over there, until the editor saves. */
        if (SplineEdit.Active)
        {
            if (SplineEdit.TryCommitMove(godotPos, godotRotDeg, out int pointIndex, out SplineEditPoint point))
            {
                SendMessage(new Packet(PacketEvent.SPLINE_EDIT_POINT_MOVED)
                {
                    spline_edit_entity = SplineEdit.EntityId,
                    spline_edit_selected = pointIndex,
                    spline_edit_points = new List<SplineEditPoint> { point },
                });
            }
            return;
        }

        if (!TryGizmoTargetPath(targetIndex, out List<uint> pathEntities, out List<uint> pathComposites))
            return;

        ShortGuid compositeId = new ShortGuid(pathComposites[pathComposites.Count - 1]);
        ShortGuid entityId = new ShortGuid(pathEntities[pathEntities.Count - 1]);

        /* Animation Mode: the drag is going to become a keyframe rather than a new position for the
           entity, so nothing is written to the level here. The gizmo has already moved the node it
           dragged, and the preview that comes straight back places it for the playhead - writing the
           data as well would leave this side believing the entity had really moved, and it would still
           be there once the mode ended. */
        if (_scene != null && !AnimationPreview.Active)
        {
            Composite composite = _scene.Content.Level.Commands.GetComposite(compositeId);
            Entity entity = composite?.GetEntityByID(entityId);
            if (entity?.variant == EntityVariant.ALIAS)
            {
                AliasEntity alias = (AliasEntity)entity;
                SyncedParameter sync = BuildPositionSync(godotPos, godotRotDeg);
                bool positionAdded = EnsureAliasPositionParameter(alias, sync);

                EntityOverride aliasOverride = _scene.TryResolveAliasOverrideNode(pathEntities);
                _scene.ApplyEntityParameter(
                    compositeId,
                    entityId,
                    sync,
                    compositeId,
                    entityId,
                    fromPointer: true,
                    pointedOverride: true,
                    aliasOverride);

                if (positionAdded)
                {
                    CommitEphemeralDeepSelectAlias(compositeId.AsUInt32, entityId.AsUInt32);
                    _scene.RefreshEntityHighlights();
                }
            }
            else
            {
                _scene.ApplyGizmoTransformToAllInstances(compositeId, entityId, godotPos, godotRotDeg);
            }
        }

        SendEntityTransform(godotPos, godotRotDeg, pathEntities, pathComposites, gesture);
    }

    /// <summary>
    /// Send a position parameter update packet to OpenCAGE for the currently selected entity.
    /// <paramref name="godotPos"/> and <paramref name="godotRotDeg"/> are in Godot parent-local space
    /// (matches the entity position parameter, not GlobalPosition). <paramref name="gesture"/> is the
    /// drag it came from (<see cref="LevelViewerTransformGizmo.NextGesture"/>), or 0. <paramref name="preview"/> is the
    /// packet's <see cref="Packet.transform_preview"/>: 0 for the edit itself.
    /// </summary>
    public void SendEntityTransform(Vector3 godotPos, Vector3 godotRotDeg,
        List<uint> pathEntities, List<uint> pathComposites, uint gesture = 0, int preview = 0)
    {
        if (pathComposites == null || pathComposites.Count == 0 ||
            pathEntities   == null || pathEntities.Count   == 0)
            return;

        // Convert Godot → Cathode space
        Vector3 cathodePos = CathodeCoordinates.PositionFromGodot(godotPos);
        Vector3 cathodeRot = CathodeCoordinates.EulerDegreesFromGodot(godotRotDeg);

        uint positionName = ShortGuidUtils.Generate("position").AsUInt32;

        SyncedParameter sync = new SyncedParameter()
        {
            name      = positionName,
            removed   = false,
            data_type = (uint)DataType.TRANSFORM,
            vector3_a = new float[] { cathodePos.X, cathodePos.Y, cathodePos.Z },
            vector3_b = new float[] { cathodeRot.X, cathodeRot.Y, cathodeRot.Z },
        };

        Packet packet = new Packet(PacketEvent.ENTITY_PARAMETER_MODIFIED)
        {
            path_entities   = pathEntities,
            path_composites = pathComposites,
            composite       = pathComposites[pathComposites.Count - 1],
            entity          = pathEntities[pathEntities.Count - 1],
            parameters      = new System.Collections.Generic.List<SyncedParameter>() { sync },
            gesture         = gesture,
            transform_preview = preview,
        };

        TryFillEntityMetadata(packet);

        //A preview is never echoed back: nothing to hold off
        if (preview != 0)
        {
            SendMessage(packet);
            return;
        }

        _suppressParameterResync = true;
        try
        {
            SendMessage(packet);
        }
        finally
        {
            // Re-enable after a short delay so echo packet is already suppressed
            Callable.From(() => { _suppressParameterResync = false; }).CallDeferred();
        }
    }

    private bool ProgressiveDeepSelectTargetsMatch(
        LevelViewerPick.SelectionTarget target,
        uint activeCompositeId,
        uint[] instancePath)
    {
        if (target.EntityIds == null
            || _progressiveDeepSelectEntityIds == null
            || target.CompositeIds == null
            || _progressiveDeepSelectCompositeIds == null
            || activeCompositeId != _progressiveDeepSelectActiveComposite
            || !PreviewVisibilitySettings.InstancePathsEqual(instancePath, _progressiveDeepSelectInstancePath))
        {
            return false;
        }

        if (_progressiveDeepSelectEntityIds.Count != target.EntityIds.Count
            || _progressiveDeepSelectCompositeIds.Count != target.CompositeIds.Count)
        {
            return false;
        }

        for (int i = 0; i < target.EntityIds.Count; i++)
        {
            if (_progressiveDeepSelectEntityIds[i] != target.EntityIds[i])
                return false;
        }

        for (int i = 0; i < target.CompositeIds.Count; i++)
        {
            if (_progressiveDeepSelectCompositeIds[i] != target.CompositeIds[i])
                return false;
        }

        return true;
    }

    private LevelViewerPick.SelectionTarget ResolveProgressiveDeepSelectDrillTarget(
        LevelViewerPick.SelectionTarget pickedTarget,
        uint activeCompositeId,
        out int drillDepth)
    {
        drillDepth = 1;
        uint[] instancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath ?? Array.Empty<uint>();
        Commands commands = _scene?.Content?.Level?.Commands;

        if (_progressiveDeepSelectDepth <= 0
            || activeCompositeId != _progressiveDeepSelectActiveComposite
            || !PreviewVisibilitySettings.InstancePathsEqual(instancePath, _progressiveDeepSelectInstancePath))
        {
            return pickedTarget;
        }

        uint pickedLeafId = pickedTarget.LeafEntityId;
        bool sameGeometryPick = ProgressiveDeepSelectTargetsMatch(pickedTarget, activeCompositeId, instancePath);
        bool pickingCurrentSelection = false;
        lock (_lock)
        {
            pickingCurrentSelection = _entitySelected
                && pickedLeafId != 0
                && pickedLeafId == _currentEntity;
        }

        if (!sameGeometryPick && !pickingCurrentSelection)
            return pickedTarget;

        drillDepth = _progressiveDeepSelectDepth;

        if (_progressiveDeepSelectEntityIds == null
            || _progressiveDeepSelectCompositeIds == null
            || _progressiveDeepSelectEntityIds.Count == 0)
        {
            return pickedTarget;
        }

        int pickedMaxDepth = LevelViewerPick.GetDeepSelectMaxDepth(pickedTarget, activeCompositeId, instancePath, commands);
        if (pickedMaxDepth >= drillDepth)
            return pickedTarget;

        return new LevelViewerPick.SelectionTarget(
            _progressiveDeepSelectEntityIds,
            _progressiveDeepSelectCompositeIds,
            _progressiveDeepSelectLeafId);
    }

    private int ResolveProgressiveDeepSelectDepth(LevelViewerPick.SelectionTarget target, uint activeCompositeId, Node3D hitNode)
    {
        uint[] instancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath ?? Array.Empty<uint>();
        Commands commands = _scene?.Content?.Level?.Commands;
        uint leafId = target.LeafEntityId;
        int maxDepth = LevelViewerPick.GetDeepSelectMaxDepth(target, activeCompositeId, instancePath, commands);
        if (maxDepth <= 0)
        {
            ResetProgressiveDeepSelectState();
            return 0;
        }

        bool samePick = ProgressiveDeepSelectTargetsMatch(target, activeCompositeId, instancePath);

        int depth = samePick ? _progressiveDeepSelectDepth + 1 : 0;
        //Looking through a selected markup shape changes the leaf. If the new
        //hit is inside that placement, continue there instead of starting over.
        if (!samePick && _scene.TryGetSelectedEntity(out Node3D selected)
            && selected.IsAncestorOf(hitNode)
            && selected.GetNodeOrNull<MeshInstance3D>(AlienScene.MarkupNodePath) is MeshInstance3D markup
            && markup.IsVisibleInTree())
        {
            var placement = LevelViewerPick.BuildSelectionTarget(selected, _scene.ParentNode, _scene.NodeEntities);
            if (placement.HasValue)
                depth = LevelViewerPick.GetDeepSelectMaxDepth(placement.Value, activeCompositeId, instancePath, commands) + 1;
        }
        depth = Math.Min(depth, maxDepth);

        _progressiveDeepSelectLeafId = leafId;
        _progressiveDeepSelectDepth = depth;
        _progressiveDeepSelectActiveComposite = activeCompositeId;
        _progressiveDeepSelectInstancePath = (uint[])instancePath.Clone();
        _progressiveDeepSelectEntityIds = target.EntityIds != null
            ? new List<uint>(target.EntityIds)
            : null;
        _progressiveDeepSelectCompositeIds = target.CompositeIds != null
            ? new List<uint>(target.CompositeIds)
            : null;

        return depth;
    }

    private void ResetProgressiveDeepSelectState()
    {
        _progressiveDeepSelectLeafId = 0;
        _progressiveDeepSelectDepth = 0;
        _progressiveDeepSelectActiveComposite = 0;
        _progressiveDeepSelectInstancePath = Array.Empty<uint>();
        _progressiveDeepSelectEntityIds = null;
        _progressiveDeepSelectCompositeIds = null;
    }

    private bool TryPickDeepSelectViaAlias(
        LevelViewerPick.SelectionTarget target,
        uint ownerCompositeId,
        Commands commands,
        int deepSelectDepth,
        out List<uint> pathEntities,
        out List<uint> pathComposites,
        out bool createdNewAlias,
        bool allowCreate = true)
    {
        pathEntities = null;
        pathComposites = null;
        createdNewAlias = false;

        if (commands == null || ownerCompositeId == 0)
            return false;

        Composite ownerComposite = commands.GetComposite(new ShortGuid(ownerCompositeId));
        if (ownerComposite == null)
            return false;

        uint[] instancePath = PreviewVisibilitySettings.ActiveInstanceEntityPath ?? Array.Empty<uint>();
        if (LevelViewerPick.GetDeepSelectMaxDepth(target, ownerCompositeId, instancePath, commands) <= 0)
            return false;

        bool builtHierarchy = deepSelectDepth > 0
            ? LevelViewerPick.TryBuildDeepSelectAliasHierarchyPath(
                target,
                ownerCompositeId,
                instancePath,
                deepSelectDepth,
                out ShortGuid[] hierarchy,
                commands)
            : LevelViewerPick.TryBuildAliasHierarchyPath(target, ownerCompositeId, instancePath, out hierarchy, commands);
        if (!builtHierarchy)
            return false;

        if (!LevelViewerPick.TryFindAliasWithPath(ownerComposite, hierarchy, out AliasEntity alias))
        {
            //Only one already there will do - a box that has made as many as it may
            if (!allowCreate)
                return false;

            ShortGuid aliasId = ShortGuidUtils.GenerateRandom();
            alias = new AliasEntity(aliasId, hierarchy);
            ownerComposite.AddAlias(alias);
            _scene.AddEntity(ownerComposite.shortGUID, alias.shortGUID);
            createdNewAlias = true;
        }

        if (!LevelViewerPick.TryBuildAliasSelectionPath(
                target,
                ownerCompositeId,
                alias.shortGUID.AsUInt32,
                GetSyncedPathCompositesSnapshot(),
                out pathEntities,
                out pathComposites))
            return false;

        return true;
    }

    private List<uint> GetSyncedPathCompositesSnapshot()
    {
        lock (_lock)
        {
            return _pathComposites != null ? new List<uint>(_pathComposites) : null;
        }
    }

    private void UpdateEphemeralDeepSelectAliasTracking(
        List<uint> pathEntities,
        List<uint> pathComposites,
        bool entitySelected)
    {
        if (PreviewVisibilitySettings.DeepSelectMode == PreviewVisibilitySettings.DeepSelectModeKind.None)
            return;

        if (!entitySelected
            || pathEntities == null
            || pathEntities.Count == 0
            || pathComposites == null
            || pathComposites.Count == 0
            || _scene?.Content?.Level == null)
        {
            ClearEphemeralDeepSelectAliasTracking();
            return;
        }

        uint compositeId = pathComposites[pathComposites.Count - 1];
        uint entityId = pathEntities[pathEntities.Count - 1];
        Composite composite = _scene.Content.Level.Commands.GetComposite(new ShortGuid(compositeId));
        Entity entity = composite?.GetEntityByID(new ShortGuid(entityId));
        /* Only ever adds: aliases that are no longer selected have already been let go of by the
           abandonment check, and the ones still selected have to stay tracked. */
        if (entity is AliasEntity alias && IsAliasParameterFree(alias))
            TrackEphemeralDeepSelectAlias(compositeId, entityId);
    }

    /* The same for a box: every alias it left selected is tracked, not only the one leading. */
    private void UpdateEphemeralDeepSelectAliasTracking(List<uint> pathComposites, List<uint> selectionEntities)
    {
        if (PreviewVisibilitySettings.DeepSelectMode == PreviewVisibilitySettings.DeepSelectModeKind.None
            || pathComposites == null
            || pathComposites.Count == 0
            || selectionEntities == null
            || _scene?.Content?.Level == null)
        {
            return;
        }

        uint compositeId = pathComposites[pathComposites.Count - 1];
        Composite composite = _scene.Content.Level.Commands.GetComposite(new ShortGuid(compositeId));
        if (composite == null)
            return;

        for (int i = 0; i < selectionEntities.Count; i++)
        {
            if (composite.GetEntityByID(new ShortGuid(selectionEntities[i])) is AliasEntity alias && IsAliasParameterFree(alias))
                TrackEphemeralDeepSelectAlias(compositeId, selectionEntities[i]);
        }
    }

    private static bool IsAliasParameterFree(AliasEntity alias)
    {
        return alias != null && (alias.parameters == null || alias.parameters.Count == 0);
    }

    private void TrackEphemeralDeepSelectAlias(uint compositeId, uint aliasEntityId)
    {
        if (aliasEntityId == 0 || _ephemeralDeepSelectAliases.Contains((compositeId, aliasEntityId)))
            return;

        _ephemeralDeepSelectAliases.Add((compositeId, aliasEntityId));
    }

    private void ClearEphemeralDeepSelectAliasTracking()
    {
        _ephemeralDeepSelectAliases.Clear();
    }

    private void ClearEphemeralDeepSelectAliasTrackingIfMatch(uint compositeId, uint entityId)
    {
        _ephemeralDeepSelectAliases.Remove((compositeId, entityId));
    }

    private void CommitEphemeralDeepSelectAlias(uint compositeId, uint aliasEntityId)
    {
        _ephemeralDeepSelectAliases.Remove((compositeId, aliasEntityId));
    }

    private void TryCommitEphemeralDeepSelectAliasAfterParameterSync(uint compositeId, uint entityId)
    {
        if (entityId == 0 || !_ephemeralDeepSelectAliases.Contains((compositeId, entityId)))
            return;

        if (_scene?.Content?.Level == null)
            return;

        Composite composite = _scene.Content.Level.Commands.GetComposite(new ShortGuid(compositeId));
        Entity entity = composite != null
            ? GetEntity(composite, new ShortGuid(entityId), EntityVariant.ALIAS)
            : null;
        if (entity is AliasEntity alias && !IsAliasParameterFree(alias))
            CommitEphemeralDeepSelectAlias(compositeId, entityId);
    }

    private void TryReleaseEphemeralDeepSelectAliasIfAbandoned(uint newSelectedEntityId, uint newSelectedCompositeId)
    {
        for (int i = _ephemeralDeepSelectAliases.Count - 1; i >= 0; i--)
        {
            (uint compositeId, uint entityId) = _ephemeralDeepSelectAliases[i];
            if (IsInCurrentSelection(compositeId, entityId, newSelectedEntityId, newSelectedCompositeId))
                continue;

            ReleaseEphemeralDeepSelectAliasAt(i);
        }
    }

    /* An alias that is still one of the selected entities is not abandoned - ctrl-clicking a second
       nested entity leaves the first one selected, so it has to stay. */
    private bool IsInCurrentSelection(uint compositeId, uint entityId, uint newSelectedEntityId, uint newSelectedCompositeId)
    {
        if (entityId == newSelectedEntityId && (newSelectedCompositeId == 0 || newSelectedCompositeId == compositeId))
            return true;

        List<uint> selection = _selectionEntities;
        return selection != null
            && selection.Contains(entityId)
            && (_currentComposite == 0 || _currentComposite == compositeId);
    }

    private void TryReleaseEphemeralDeepSelectAlias()
    {
        for (int i = _ephemeralDeepSelectAliases.Count - 1; i >= 0; i--)
            ReleaseEphemeralDeepSelectAliasAt(i);
    }

    private void ReleaseEphemeralDeepSelectAliasAt(int index)
    {
        (uint compositeId, uint entityId) = _ephemeralDeepSelectAliases[index];
        _ephemeralDeepSelectAliases.RemoveAt(index);

        if (_scene?.Content?.Level == null)
            return;

        Composite composite = _scene.Content.Level.Commands.GetComposite(new ShortGuid(compositeId));
        AliasEntity alias = composite != null
            ? GetEntity(composite, new ShortGuid(entityId), EntityVariant.ALIAS) as AliasEntity
            : null;

        if (alias == null || !IsAliasParameterFree(alias))
            return;

        /* Not removed here. Whether the alias was used is OpenCAGE's to say - it may have been edited
         * there, or been given a flowgraph node, neither of which this side can see - so it is offered
         * back (ENTITY_ALIAS_RELEASED) and stays put until OpenCAGE's ENTITY_DELETED takes it away. */
        _pendingEphemeralDeepSelectReleases.Add((compositeId, entityId));
    }

    private static bool EnsureAliasPositionParameter(AliasEntity alias, SyncedParameter sync)
    {
        if (alias == null || alias.GetParameter("position") != null || sync == null)
            return false;

        Vector3 cathodePos = new Vector3(sync.vector3_a[0], sync.vector3_a[1], sync.vector3_a[2]);
        Vector3 cathodeRot = new Vector3(sync.vector3_b[0], sync.vector3_b[1], sync.vector3_b[2]);
        alias.AddParameter("position", new cTransform(cathodePos, cathodeRot));
        return true;
    }

    private void SendAliasEntityAdded(
        Composite ownerComposite,
        AliasEntity alias,
        List<uint> pathEntities,
        List<uint> pathComposites)
    {
        Packet packet = BuildAliasEntityAddedPacket(ownerComposite, alias, pathEntities, pathComposites);
        _viewerOriginatedEntityAdds.Add(alias.shortGUID.AsUInt32);
        SendMessage(packet);
    }

    private static Packet BuildAliasEntityAddedPacket(
        Composite ownerComposite,
        AliasEntity alias,
        List<uint> pathEntities,
        List<uint> pathComposites,
        List<uint> selectionEntities = null)
    {
        return new Packet(PacketEvent.ENTITY_ADDED)
        {
            composite = ownerComposite.shortGUID.AsUInt32,
            entity = alias.shortGUID.AsUInt32,
            entity_variant = EntityVariant.ALIAS,
            entity_pointed = alias.alias.pathUint,
            path_entities = pathEntities ?? new List<uint>(),
            path_composites = pathComposites ?? new List<uint>(),
            //Added as part of a multi-selection: OpenCAGE selects the whole set once it has the alias
            selection_entities = selectionEntities != null && selectionEntities.Count > 1
                ? new List<uint>(selectionEntities)
                : new List<uint>(),
        };
    }

    private static SyncedParameter BuildPositionSync(Vector3 godotPos, Vector3 godotRotDeg)
    {
        Vector3 cathodePos = CathodeCoordinates.PositionFromGodot(godotPos);
        Vector3 cathodeRot = CathodeCoordinates.EulerDegreesFromGodot(godotRotDeg);
        return new SyncedParameter()
        {
            name = ShortGuidUtils.Generate("position").AsUInt32,
            removed = false,
            data_type = (uint)DataType.TRANSFORM,
            vector3_a = new float[] { cathodePos.X, cathodePos.Y, cathodePos.Z },
            vector3_b = new float[] { cathodeRot.X, cathodeRot.Y, cathodeRot.Z },
        };
    }

    private void ApplyEntityAddedParameters(Entity entity, List<SyncedParameter> parameters)
    {
        if (entity == null || parameters == null || parameters.Count == 0 || _scene?.Content == null)
            return;

        foreach (SyncedParameter sync in parameters)
            ParameterSync.ApplyToEntity(entity, sync, _scene.Content);
    }

    /* A composite this viewer only knows by id (added this session) takes its name from the first packet that carries one */
    private void NameComposite(Packet packet)
    {
        if (packet == null || packet.composite == 0 || string.IsNullOrEmpty(packet.composite_name))
            return;
        lock (_lock)
        {
            Composite composite = _scene?.Content?.Level?.Commands?.Entries.FirstOrDefault(o => o.shortGUID.AsUInt32 == packet.composite);
            if (composite != null && string.IsNullOrEmpty(composite.name))
                composite.name = packet.composite_name;
        }
    }

    /* The script's copy of an entity, as ENTITY_ADDED (or one COMPOSITE_CONTENTS record) describes it. Call under _lock. */
    private bool AddEntityToComposite(Composite composite, uint entityUint, EntityVariant variant, uint function, List<uint> pointed, List<SyncedParameter> parameters)
    {
        ShortGuid entityId = new ShortGuid(entityUint);
        if (composite.GetEntityByID(entityId) != null)
            return false;
        switch (variant)
        {
            case EntityVariant.FUNCTION:
            {
                FunctionEntity functionEntity = new FunctionEntity() { shortGUID = entityId, function = new ShortGuid(function) };
                composite.AddFunction(functionEntity);
                ApplyEntityAddedParameters(functionEntity, parameters);
                TakeBackLinks(composite, functionEntity);
                ModelReferenceMaterialMapping.NoteEntityAdded(composite, functionEntity);
                return true;
            }
            case EntityVariant.VARIABLE:
            {
                VariableEntity variableEntity = new VariableEntity() { shortGUID = entityId };
                composite.AddVariable(variableEntity);
                ApplyEntityAddedParameters(variableEntity, parameters);
                TakeBackLinks(composite, variableEntity);
                ModelReferenceMaterialMapping.NoteEntityAdded(composite, variableEntity);
                return true;
            }
            case EntityVariant.ALIAS:
            {
                EntityPath aliasPath = new EntityPath() { path = PathOf(pointed) };
                AliasEntity aliasEntity = new AliasEntity() { shortGUID = entityId, alias = aliasPath };
                composite.AddAlias(aliasEntity);
                ApplyEntityAddedParameters(aliasEntity, parameters);
                TakeBackLinks(composite, aliasEntity);
                ModelReferenceMaterialMapping.NoteEntityAdded(composite, aliasEntity);
                return true;
            }
            case EntityVariant.PROXY:
            {
                EntityPath proxy = new EntityPath() { path = PathOf(pointed) };
                ProxyEntity proxyEntity = new ProxyEntity() { shortGUID = entityId, proxy = proxy };
                composite.AddProxy(proxyEntity);
                ApplyEntityAddedParameters(proxyEntity, parameters);
                TakeBackLinks(composite, proxyEntity);
                ModelReferenceMaterialMapping.NoteEntityAdded(composite, proxyEntity);
                return true;
            }
        }
        return false;
    }

    //An entity back under an id it was removed from keeps the links out of it it had (see _linksOfRemoved). Under _lock.
    private void TakeBackLinks(Composite composite, Entity entity)
    {
        if (_linksOfRemoved.Remove((composite.shortGUID.AsUInt32, entity.shortGUID.AsUInt32), out List<EntityConnector> links) && entity.childLinks.Count == 0)
            entity.childLinks.AddRange(links);
    }

    private static ShortGuid[] PathOf(List<uint> pointed)
    {
        ShortGuid[] path = new ShortGuid[pointed?.Count ?? 0];
        for (int i = 0; i < path.Length; i++)
            path[i] = new ShortGuid(pointed[i]);
        return path;
    }

    private static bool IsEmbeddedInOpenCage =>
        OS.GetEnvironment("OPENCAGE_EMBEDDED") == "1";

    private void ScheduleEmbeddedInputFocusRestore()
    {
        if (!IsEmbeddedInOpenCage)
            return;

        SceneTree tree = GetTree();
        if (tree == null)
            return;

        Callable.From(RestoreEmbeddedInputFocus).CallDeferred();
        SceneTreeTimer timer = tree.CreateTimer(0.05);
        timer.Timeout += () => RestoreEmbeddedInputFocus();
    }

    private void RestoreEmbeddedInputFocus()
    {
        // Deferred/timer callback: the node may have left the tree in the meantime.
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
            return;

        Window window = GetViewport()?.GetWindow();
        if (window == null)
            return;

        IntPtr hwnd = (IntPtr)DisplayServer.WindowGetNativeHandle(
            DisplayServer.HandleType.WindowHandle,
            window.GetWindowId());
        if (hwnd == IntPtr.Zero)
            return;

        if (IsAnyMouseButtonPressed() && GetCapture() != hwnd)
            return;

        if (!LevelViewerEmbeddedFocus.IsMouseOverMainWindow())
            return;

        if (GetFocus() != hwnd)
            SetFocus(hwnd);
    }

    private static bool IsAnyMouseButtonPressed()
    {
        const int VK_LBUTTON = 0x01;
        const int VK_RBUTTON = 0x02;
        const int VK_MBUTTON = 0x04;
        return IsKeyDown(VK_LBUTTON) || IsKeyDown(VK_RBUTTON) || IsKeyDown(VK_MBUTTON);
    }

    private static int ResolveWebSocketPort()
    {
        string envPort = OS.GetEnvironment("OPENCAGE_WS_PORT");
        if (int.TryParse(envPort, out int parsedEnvPort) && parsedEnvPort > 0)
            return parsedEnvPort;

        string[] args = OS.GetCmdlineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--opencage-ws-port=", StringComparison.Ordinal))
            {
                if (int.TryParse(arg.Substring("--opencage-ws-port=".Length), out int parsedArgPort) && parsedArgPort > 0)
                    return parsedArgPort;
            }
            else if (arg == "--opencage-ws-port" && i + 1 < args.Length
                && int.TryParse(args[i + 1], out int nextArgPort) && nextArgPort > 0)
            {
                return nextArgPort;
            }
        }

        return DefaultWebSocketPort;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetCapture();

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}
