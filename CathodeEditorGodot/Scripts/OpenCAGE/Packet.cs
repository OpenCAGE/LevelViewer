using CATHODE.Scripting;
using System;
using System.Collections.Generic;

namespace OpenCAGE.UnityConnection
{
    public enum PacketEvent
    {
        LEVEL_LOADED,

        COMPOSITE_SELECTED,
        COMPOSITE_RELOADED,
        COMPOSITE_DELETED,
        COMPOSITE_ADDED,

        ENTITY_SELECTED,
        ENTITY_MOVED,
        ENTITY_DELETED,
        ENTITY_ADDED,
        ENTITY_RESOURCE_MODIFIED,
        ENTITY_PARAMETER_MODIFIED,

        RENDER_FILTERS_CHANGED,
        MATERIAL_MAPPING_MODIFIED,
        SETTINGS_CHANGED,
        VIEWER_LOG,
        VIEWER_POPULATE_STARTED,
        VIEWER_POPULATE_FINISHED,
        VIEWPORT_MODE_CHANGED,
        GENERIC_DATA_SYNC,

        // Level Viewer -> OpenCAGE: create an entity of create_function_type at `position` (creation mode).
        ENTITY_CREATE_REQUEST,

        // Level Viewer -> OpenCAGE: delete what is selected there (Delete pressed in the viewport).
        // The level data lives on the OpenCAGE side, so it does the deleting and answers with
        // ENTITY_DELETED as it would for a deletion made in the editor.
        ENTITY_DELETE_REQUEST,

        // Level Viewer -> OpenCAGE: copy the given entity to the shared entity clipboard (Ctrl+C).
        ENTITY_CLIPBOARD_COPY,
        // Level Viewer -> OpenCAGE: paste the shared entity clipboard into the given composite (Ctrl+V).
        ENTITY_CLIPBOARD_PASTE,

        // OpenCAGE -> Level Viewer: something was dropped on the viewport at drop_viewport_x/y. Only
        // this side has the geometry, so it raycasts the position and answers with ENTITY_CREATE_REQUEST.
        VIEWPORT_DROP_REQUEST,

        // OpenCAGE -> Level Viewer: models, materials, textures or shaders were edited. The tables that
        // changed were written to a scratch folder (resource_sync_* paths, null = unchanged) for this side
        // to load and patch into the level it already has, so nothing has to be reloaded.
        LEVEL_RESOURCES_MODIFIED,

        // Level Viewer -> OpenCAGE: the alias its deep-select created was deselected before anything
        // was done with it on that side. OpenCAGE deletes it (answering with ENTITY_DELETED, as for any
        // deletion) unless it has since been given a reason to stay there: an edit, or a flowgraph node.
        ENTITY_ALIAS_RELEASED,

        // OpenCAGE -> Level Viewer: the level was saved, so the generated navigation data on disk
        // (STATE_x/NAV_MESH, COVER, SPOTTING_POSITIONS, ...) has been rewritten - an instanced save
        // regenerates all of it. This side reads those files itself, so it re-reads them rather than
        // being sent them, and redraws whichever state overlay is showing.
        LEVEL_STATE_RESOURCES_MODIFIED,

        // OpenCAGE -> Level Viewer: the zone table, recalculated from the live level. Zone membership
        // is decided entirely by links (a Zone's 'composites' pin -> TriggerSequences -> their entries),
        // and links are not part of the entity sync, so this side works it out and sends the answer
        // rather than the viewer trying to keep up with it.
        // Appended, not inserted: these travel as numbers, so an existing event's value must not move.
        ZONES_CHANGED,

        // Level Viewer -> OpenCAGE: Ctrl+Z / Ctrl+Y (or Ctrl+Shift+Z) pressed with the viewport focused.
        // The undo stack lives on the OpenCAGE side and the viewport is a separate process, so its
        // window never sees those keys through the WinForms chords - it has to ask.
        UNDO_REQUEST,
        REDO_REQUEST,

        // OpenCAGE -> Level Viewer: the CAGEAnimation editor is in Animation Mode, and these are the
        // parameter values its tracks hold at the time on the playhead. The animation is being edited
        // in OpenCAGE, so only that side can evaluate it - this carries the answers, not the curves.
        // Applied as a transient override on top of the scene: the level data is never written, and
        // clearing it (animation_preview_active = false) puts every node it touched back.
        // Appended, not inserted: these travel as numbers, so an existing event's value must not move.
        ANIMATION_PREVIEW,
        
        SAVE_REQUEST,
        SAVE_AND_BUILD_REQUEST,
        // Level Viewer -> OpenCAGE: Shift was held when a gizmo drag began, so the drag is meant for a
        // COPY of what is selected (3ds Max's shift-clone). The level data lives on the OpenCAGE side,
        // so it makes the copies - in place, undoable as one step - and selects them, which reaches
        // the viewer as the usual ENTITY_ADDED + ENTITY_SELECTED and is what hands the drag over.
        ENTITY_DUPLICATE_REQUEST,

        // Level Viewer -> OpenCAGE: files were dropped on the viewport window. Godot owns that window's
        // drop target, so a package (.ocp / .omp) dropped there is handed to OpenCAGE to open, the
        // same as a drop anywhere else on the editor. Carries `dropped_files`.
        FILES_DROPPED,

        // OpenCAGE -> Level Viewer: every entity of one composite (`composite`), in `composite_entities`.
        // Sent for a composite that arrives already populated (an import), instead of one ENTITY_ADDED
        // per entity - a mission script is a thousand of those.
        COMPOSITE_CONTENTS,

        // OpenCAGE -> Level Viewer: a run of composite/entity changes is starting (an import) that ends
        // with the scene being rebuilt, so until SCENE_BATCH_END the viewer keeps its script copy up to
        // date and leaves the scene alone - tearing the old nodes down one composite at a time is work
        // the rebuild throws away, and it keeps the viewer's thread busy for seconds.
        SCENE_BATCH_BEGIN,
        SCENE_BATCH_END,

        // OpenCAGE -> Level Viewer: the shared entity clipboard was set or emptied (a copy made anywhere in
        // the editor, or a level load), with `entity_clipboard_has_content` saying which. The viewport's
        // context menu greys Paste out when there is nothing to paste. Built like OpenCAGE's other packets,
        // with the selection on it, so a viewer from before this takes it as a re-sync of what it has.
        ENTITY_CLIPBOARD_CHANGED,

        // Level Viewer -> OpenCAGE: a right click in the viewport (pressed and let go without a drag) wants
        // the context menu. OpenCAGE draws it - a WinForms menu, themed with the rest of the editor - so this
        // carries only what the viewer alone knows: where the click landed (context_menu_viewport_x/y, a 0-1
        // fraction like a drop's) and which entries have anything to act on (the context_menu_* flags). What
        // the click landed on has been selected first, through the ordinary ENTITY_SELECTED before this.
        VIEWPORT_CONTEXT_MENU,

        // Level Viewer -> OpenCAGE: input arrived in the viewport while OpenCAGE's context menu was up - a
        // click of any button, or a key. A menu over another process's window never sees that input, so
        // the viewer swallows it (the click selects nothing, looks nowhere) and asks for the menu to close.
        VIEWPORT_CONTEXT_MENU_DISMISS,

        // OpenCAGE -> Level Viewer: run one of the viewport's own actions, named by `viewport_action`: a
        // context menu entry whose implementation lives in the viewer (what its shortcut does), or the menu
        // opening and closing, so the viewer knows to hand its next input to the menu. Built like OpenCAGE's
        // other packets, with the selection on it, so a viewer from before this takes it as a re-sync.
        VIEWPORT_ACTION,

        // OpenCAGE -> Level Viewer: take a square preview of each composite in `preview_composites` (its ShortGuid
        // as a number; empty = every composite of the loaded level), its content framed in the middle of a transparent
        // square `preview_size` pixels across (0 = the default), written as <composite>.png into
        // `preview_output_dir`. Each composite is captured as it looks opened on its own - built as the composite
        // on screen, not as an instance inside the level with the level's material remaps and overrides - so the
        // scene is rebuilt for every composite captured and, with `preview_restore_view`, put back afterwards. A
        // composite that draws nothing leaves a zero-byte <composite>.empty beside where its PNG would be. With
        // `preview_skip_existing`, a composite whose PNG or .empty is already there is left alone (a run over every
        // level meets the same library composite many times). `preview_request_id` is echoed back. Answered by
        // COMPOSITE_PREVIEW_CAPTURED once the lot is done.
        COMPOSITE_PREVIEW_CAPTURE_REQUEST,

        // Level Viewer -> OpenCAGE: what a COMPOSITE_PREVIEW_CAPTURE_REQUEST produced - one CompositePreviewResult
        // per composite asked for, in `preview_results`, with the request's `preview_request_id`.
        COMPOSITE_PREVIEW_CAPTURED,

        // Level Viewer -> OpenCAGE, while `stream_camera_pose` is on: where the viewport camera is, in the game's
        // world space (`camera_position`, `camera_forward`, `camera_up`, `camera_fov`), sent when it moves (at most
        // about 30 a second, the last pose always sent) and once when streaming starts. OpenCAGE passes it to the
        // running game (live link), whose camera then follows the viewport. `camera_in_level_space` says the viewer
        // is showing the level itself; for any other composite the pose means nothing to the game. Also, carrying a non-zero
        // `viewport_query_id`, the answer to a VIEWPORT_QUERY whatever `stream_camera_pose` is - which is not a pose of the stream.
        VIEWER_CAMERA_POSE,

        // OpenCAGE -> Level Viewer: put the viewport camera at `camera_position`, looking along `camera_forward` with
        // `camera_up` as up, in the same space VIEWER_CAMERA_POSE uses (the level's, CATHODE's axes) - e.g. where the
        // game's camera is. A viewer from before this ignores it.
        VIEWPORT_SET_CAMERA,

        // Level Viewer -> OpenCAGE: the viewport gesture `gesture` was called off after it made an undo step of its
        // own - a shift-clone whose copies were asked for, then Escape pressed (or the selection changed) before its
        // drag was let go. OpenCAGE takes that step back, and forgets it, only if it is still the latest step and was
        // made under this gesture; otherwise it does nothing. An OpenCAGE from before this ignores it, which leaves the
        // copies where they were made, as it always did.
        // Appended, not inserted: these travel as numbers, so an existing event's value must not move.
        GESTURE_CANCEL_REQUEST,

        // OpenCAGE -> Level Viewer: the spline editor's Edit in Viewport mode. The SplinePath being edited (where it is
        // selected) shows the editor's working points, each with a numbered handle, and the transform gizmo moves the
        // selected one. Nothing is written to the viewer's copy of the level; spline_edit_active = false puts the saved
        // spline back. Built like OpenCAGE's other packets, with the selection on it, so a viewer from before this takes
        // it as a re-sync of what it has. See spline_edit_*.
        SPLINE_EDIT,
        // Level Viewer -> OpenCAGE: a point's handle was clicked (spline_edit_selected).
        SPLINE_EDIT_POINT_PICKED,
        // Level Viewer -> OpenCAGE: the gizmo moved the selected point: spline_edit_selected, and the point in spline_edit_points.
        SPLINE_EDIT_POINT_MOVED,
        // Level Viewer -> OpenCAGE: Delete was pressed with a point selected (spline_edit_selected).
        SPLINE_EDIT_POINT_DELETE_REQUEST,
        // Level Viewer -> OpenCAGE: Escape was pressed - leave Edit in Viewport.
        SPLINE_EDIT_EXIT_REQUEST,

        // OpenCAGE -> Level Viewer: say where the viewport camera is now, and what lies under each of `viewport_pick_points` and
        // along each of `viewport_pick_rays`. Answered, whether or not stream_camera_pose is on, by one VIEWER_CAMERA_POSE that
        // carries the query's `viewport_query_id` and `viewport_pick_results` (see there). Built like OpenCAGE's other packets,
        // with the selection on it, so a viewer from before this takes it as a re-sync of what it has - and never answers, which
        // is how OpenCAGE tells it is too old.
        // Appended, not inserted: these travel as numbers, so an existing event's value must not move.
        VIEWPORT_QUERY,

        // OpenCAGE -> Level Viewer: the selected entity is a brush (a box or plane OpenCAGE made, which it rebuilds from its size):
        // show a handle on each face, which a drag pushes in or out along its normal (see brush_edit_*). brush_edit_active = false
        // takes them away. Built like OpenCAGE's other packets, with the selection on it, so a viewer from before this takes it
        // as a re-sync of what it has.
        BRUSH_EDIT,
        // Level Viewer -> OpenCAGE: a face handle was dragged and let go: the brush's new bounds (brush_edit_min / brush_edit_max,
        // in its own Cathode space) and which face moved (brush_edit_face). OpenCAGE rebuilds it, one undo step.
        BRUSH_EDIT_RESIZED,
        // Level Viewer -> OpenCAGE: a vertex handle on a mesh brush (BRUSH_EDIT with brush_edit_kind 2) was dragged and let go: every
        // vertex where it is now (brush_edit_vertices) and which one moved (brush_edit_vertex). OpenCAGE rebuilds it, one undo step.
        BRUSH_EDIT_VERTICES,

        // OpenCAGE -> Level Viewer: the editor-only markup of the level's composites (composite_markup, replacing whatever was sent
        // before), drawn at every instance of each one behind the Markup scene filter. Never selectable, never part of the level.
        // Built like OpenCAGE's other packets, with the selection on it, so a viewer from before this takes it as a re-sync.
        // Appended, not inserted: these travel as numbers, so an existing event's value must not move.
        COMPOSITE_MARKUP,
    }

    /// <summary>
    /// What a VIEWPORT_ACTION packet asks the viewer to do. Travels as a number in `viewport_action`, so
    /// values are only ever appended.
    /// </summary>
    public enum ViewportAction
    {
        None = 0,

        //Context menu entries the viewer implements: each is exactly what its shortcut does
        FocusOnSelection,      //Z
        SnapToFloor,           //Shift+End
        Hide,                  //H
        UnhideAll,             //Shift+H
        StepIntoComposite,     //Ctrl+middle click, where the right click was
        SelectParentComposite, //'-' out of a stepped-into composite
        DeselectAll,           //Escape

        //OpenCAGE's context menu opened for the viewer's last VIEWPORT_CONTEXT_MENU, or has closed again
        ContextMenuOpened,
        ContextMenuClosed,
    }

    /// <summary>What became of one composite a COMPOSITE_PREVIEW_CAPTURE_REQUEST asked for.</summary>
    public enum CompositePreviewStatus
    {
        Captured = 0,        //the preview was taken and written
        Empty = 1,           //the composite draws nothing, so there is no preview to take
        Failed = 2,          //something went wrong (the viewer's log says what)
        SkippedExisting = 3, //preview_skip_existing was set and the file was already there
        Unknown = 4,         //no composite of that id in the loaded level
    }

    /// <summary>One composite's outcome from a COMPOSITE_PREVIEW_CAPTURE_REQUEST.</summary>
    public class CompositePreviewResult
    {
        public uint composite;
        public string file = ""; //the PNG written, "" when none was
        public int status;        //a CompositePreviewStatus
    }

    /// <summary>A ray a VIEWPORT_QUERY casts: from `origin` along `direction`, in the space VIEWER_CAMERA_POSE uses.</summary>
    public class ViewportPickRay
    {
        public float[] origin = new float[3];
        public float[] direction = new float[3];
    }

    /// <summary>
    /// What one of a VIEWPORT_QUERY's points or rays met: the nearest surface the viewport draws and could be clicked (what a
    /// click there would land on), in the space VIEWER_CAMERA_POSE uses. One per point, then one per ray, in the order asked.
    /// </summary>
    public class ViewportPickResult
    {
        public bool hit;
        public float[] position;  //the point hit
        public float[] normal;    //the surface there, a unit vector facing back along the ray
        public float distance;    //metres from the ray's start (the camera, for a point)

        //The entity drawn there: its instance path from the composite the scene was built from (the entity last), and the
        //composite each step of it is in. Empty when what was hit belongs to no entity.
        public List<uint> path_entities = new List<uint>();
        public List<uint> path_composites = new List<uint>();

        //"model" (a model the entity draws), "preview" (an entity's stand-in shape or icon), "occlusion" (an occlusion mesh,
        //drawn while its scene filter is on) or "other"
        public string kind = "";
        //For a model: its name and LOD, the submesh's write index among the level's models, and the material drawn on it as
        //the viewer has it (remaps applied) with its index among the level's materials (-1 where unknown)
        public string model = "";
        public string lod = "";
        public int submesh = -1;
        public string material = "";
        public int material_index = -1;
    }

    /// <summary>One entity of a composite, as ENTITY_ADDED would carry it, for COMPOSITE_CONTENTS.</summary>
    public class EntityRecord
    {
        public uint entity;
        public EntityVariant entity_variant;
        public uint entity_function; //For function entities
        public List<uint> entity_pointed; //For alias/proxy entities
        public List<SyncedParameter> parameters = new List<SyncedParameter>();
    }

    /// <summary>
    /// One entity instance a CAGEAnimation drives, and the value its tracks hold for one parameter at
    /// the previewed time. Addressed by instance path rather than by id because the same entity in two
    /// placements of a composite is two different things to animate, and only one of them is meant.
    /// </summary>
    public class SyncedAnimationTarget
    {
        public List<uint> path = new List<uint>(); //instance path from the composite the viewer populated

        public uint parameter;  //the parameter's ShortGuid
        public uint data_type;  //DataType of the value below

        //TRANSFORM: position and rotation, in the same Cathode space a position parameter is stored in
        public float[] vector3_a;
        public float[] vector3_b;
    }

    public class Packet
    {
        public Packet(PacketEvent packet_event = PacketEvent.GENERIC_DATA_SYNC)
        {
            this.packet_event = packet_event;
        }

        //Packet metadata
        public PacketEvent packet_event;
        public int version = 21;

        //Setup metadata
        public string level_name = "";
        public string system_folder = "";

        // Matched on VIEWER_POPULATE_* packets to ignore reordered websocket messages.
        public uint populate_token = 0;

        //Selection metadata
        public List<uint> path_entities = new List<uint>();
        public List<uint> path_composites = new List<uint>();
        public uint entity;
        public uint composite;
        //With COMPOSITE_ADDED, COMPOSITE_SELECTED and COMPOSITE_RELOADED: what the composite is called, for a
        //viewer that has only ever been told its id (a composite added this session)
        public string composite_name = "";
        //With COMPOSITE_CONTENTS: every entity of `composite`
        public List<EntityRecord> composite_entities = new List<EntityRecord>();

        // Everything selected in `composite`, `entity` first, when more than one thing is selected.
        // Empty means the selection is just `entity` - the usual case - so a one-entity selection is
        // untouched by any of this. `entity` stays the one the inspector, the camera and the gizmo's
        // own orientation follow; the rest come along for highlighting and for being transformed with it.
        public List<uint> selection_entities = new List<uint>();

        //Transform
        public bool has_transform = false;
        public System.Numerics.Vector3 position = new System.Numerics.Vector3();
        public System.Numerics.Vector3 rotation = new System.Numerics.Vector3();

        //Renderable resource
        public List<Tuple<int, int>> renderable = new List<Tuple<int, int>>(); //Model Index, Material Index

        //Generic parameter sync
        public List<SyncedParameter> parameters = new List<SyncedParameter>();

        //Modified entity info
        public EntityVariant entity_variant;
        public uint entity_function; //For function entities
        //Composite to instance (its ShortGuid) instead of creating a function entity, 0 = function entity
        public uint create_composite_instance = 0;
        public List<uint> entity_pointed; //For alias/proxy entities

        //Viewport drag & drop (VIEWPORT_DROP_REQUEST): where the drop landed, as a 0-1 fraction of the
        //viewport's size. A fraction rather than pixels because the host panel and the viewer window
        //need not agree on DPI.
        public float drop_viewport_x = 0f;
        public float drop_viewport_y = 0f;

        //Resource sync (LEVEL_RESOURCES_MODIFIED): scratch copies of the tables that changed, null where
        //one didn't. Textures and models are matched by name on the receiving side; the lists say which
        //existing ones had their binary replaced, since only the sender can tell that from the metadata.
        public string resource_sync_textures = null;
        public string resource_sync_shaders = null;
        public string resource_sync_materials = null;
        public string resource_sync_models = null;
        public List<string> resource_changed_textures = new List<string>();
        public List<string> resource_changed_models = new List<string>();
        //Materials are matched by position, so a deleted one would shift every material after it onto its
        //neighbour: the positions (in the receiver's current table) that are gone, to be dropped first
        public List<int> resource_removed_materials = new List<int>();

        //Files dropped on the viewport window (FILES_DROPPED): absolute paths, as the OS gave them
        public List<string> dropped_files = new List<string>();

        //Track if things have changed
        public bool dirty = false;

        //Settings
        public bool focus_object = false;
        public bool fix_camera_to_selected = false;
        public bool show_camera_position = true;
        public bool hide_nested_script_entities = false;
        public bool model_reference_wireframe = false;
        public bool highlight_aliases = true;
        public bool highlight_proxies = true;
        public float transform_grid_snap = 0f;
        public float rotation_snap_degrees = 0f;
        // Vertex snapping kept on from the Transform Snap menu ('Vertex'); holding V during a drag is
        // the momentary form and never travels - the viewer reads the key itself.
        public bool transform_vertex_snap = false;
        public int deep_select_mode = 0;
        public int gizmo_mode = 0;
        // Entity creation mode: FunctionType (uint) to place on viewport click, 0 = creation mode off.
        public uint create_function_type = 0;
        public Dictionary<uint, bool> box_render_filters = new Dictionary<uint, bool>();
        // Scene geometry filters that arent tied to a FunctionType, keyed by SceneFilterKind name.
        public Dictionary<string, bool> scene_render_filters = new Dictionary<string, bool>();
        // State info overlays: index into Level.StateResources, or -1 for off.
        public int show_navmesh_state = -1;
        public int show_cover_state = -1;
        public bool show_navmesh_metadata = false;
        public bool show_cover_metadata = false;
        public bool hide_backstage_navmesh = false;
        public int metadata_range = LevelViewerViewportDefinitions.DefaultMetadataRange;
        // Tint the level's geometry by the zone each part of it belongs to ('Show Zones' on the toolbar).
        public bool show_zones = false;

        // How the viewer marks the selected entity (LevelViewerHighlightMode).
        public int selection_highlight_mode = 0;

        // Level Viewer log line forwarded to OpenCAGE (VIEWER_LOG).
        public string log_message = "";
        public bool log_is_error = false;

        public SyncedMaterialMappingSet material_mapping = null;

        // The level's zones and what each one covers (ZONES_CHANGED). Null on every other packet - it
        // is only ever sent when it has been recalculated, never as part of the generic metadata.
        public List<SyncedZone> zones = null;

        // Instance paths, from the level root, of entities that ride along with the selection for
        // highlighting only: a TriggerSequence's members. Paths rather than ids because a member can
        // live any number of composites down from the one the sequence is in, so an id on its own
        // would not say which instance of it is meant.
        public List<List<uint>> selection_entity_paths = null;

        // Animation Mode in the CAGEAnimation editor (ANIMATION_PREVIEW). `animation_preview_active`
        // false clears everything the preview is holding; the list is what it holds at
        // `animation_preview_time`, and is the WHOLE set each time rather than a delta, so a target
        // that has stopped being animated is restored by simply no longer being in it.
        public bool animation_preview_active = false;
        public float animation_preview_time = 0f;
        public List<SyncedAnimationTarget> animation_preview = null;

        // Level Viewer -> OpenCAGE: every packet one viewport gesture sends carries the same non-zero id.
        // A gizmo drag of several entities is an ENTITY_PARAMETER_MODIFIED per entity, a shift-clone is an
        // ENTITY_DUPLICATE_REQUEST and then the drag that carries the copies, and Shift+End is a packet per
        // entity it lands - OpenCAGE records all of one gesture as a single undo step. 0 = not part of one,
        // which is also what a viewer from before this sends, so the two still talk.
        public uint gesture = 0;

        // Level Viewer -> OpenCAGE, on ENTITY_PARAMETER_MODIFIED: 0 = an edit, as it always was. 1 = a gizmo drag still
        // under way, sent a few times a second: where the entity is now, for OpenCAGE to show (the inspector, Live Link)
        // without recording it - the drag's own edit follows when it is let go. 2 = that drag ended without an edit for
        // this entity (called off, or let go where it started): OpenCAGE puts back what the level holds. A viewer from
        // before this sends 0, and an OpenCAGE from before this reads 1 and 2 as edits, so the two are built together.
        public int transform_preview = 0;

        // Level Viewer -> OpenCAGE, on ENTITY_ADDED: more entities of the selection this packet carries are
        // still to be added after it (a box in advanced deep select makes an alias for every nested entity it
        // takes), so OpenCAGE adds this one without selecting anything yet. The last packet of the run has it
        // false and selects the lot in one go. False is also what a viewer from before this sends.
        public bool selection_follows = false;

        // OpenCAGE -> Level Viewer: whether the shared entity clipboard has anything on it. Every packet
        // OpenCAGE builds with its metadata says, and ENTITY_CLIPBOARD_CHANGED says when it changes. Null on
        // a packet that doesn't say - anything the viewer sends, anything from an OpenCAGE from before this -
        // so the viewer only takes it from one that does, and until one has Paste stays available.
        public bool? entity_clipboard_has_content = null;

        // OpenCAGE -> Level Viewer, with the rest of the settings: draw the level's galaxy (its starfield) as the
        // sky, as the game does, rather than the plain sky (Options > Viewport > Render Galaxy). True is also what
        // an OpenCAGE from before this means by never saying, so a viewer from after it shows the stars.
        public bool render_galaxy = true;

        // OpenCAGE -> Level Viewer, with the rest of the settings: draw the distance fog the level switches on as it starts, as
        // the game does (Options > Viewport > Render Distance Fog, off by default). Off, the whole level shows clear however far out the
        // camera goes - and off is what an OpenCAGE from before this means by never saying.
        public bool render_fog = false;

        // OpenCAGE -> Level Viewer, with the rest of the settings: draw the level's water (SimpleWater sheets, puddles and their
        // caustics) and its planets (Options > Viewport > Render Water / Render Planets). True is what an OpenCAGE from
        // before these means by never saying. render_planets is the option's own value: the viewer draws planets only while
        // render_galaxy is on as well.
        public bool render_water = true;
        public bool render_planets = true;

        // OpenCAGE -> Level Viewer, with the rest of the settings: mirror the water as the game does, from the level drawn again
        // (Options > Viewport > Use Planar Reflections, under Render Water); off, the cheaper screen-space reflection. True by
        // default.
        public bool planar_reflections = true;

        // OpenCAGE -> Level Viewer, with the rest of the settings: how the viewport smooths edges (LevelViewerAntialiasMode,
        // Options > Viewport > Anti-aliasing). An OpenCAGE from before this never says, and gets the default.
        public int antialias_mode = (int)LevelViewerViewportDefinitions.DefaultAntialiasMode;

        // OpenCAGE -> Level Viewer, with the rest of the settings: how far the viewport draws each model by its size
        // (LevelViewerDrawDistance, Options > Viewport > Draw Distance). An OpenCAGE from before this never says, and gets the default.
        public int draw_distance = (int)LevelViewerViewportDefinitions.DefaultDrawDistance;

        // LEVEL_RESOURCES_MODIFIED: a scratch copy of GALAXY.ITEMS_BIN when the galaxy was regenerated (the Galaxy
        // Editor), null when it wasn't. Loaded and shown like the other resource_sync_* tables.
        public string resource_sync_galaxy = null;

        // OpenCAGE -> Level Viewer, on LEVEL_LOADED: the level was read from disk again although it is the one the
        // viewer already holds (loaded again by hand, often to throw away unsaved changes), so the viewer reads it
        // again too rather than keeping what it has. False is what the LEVEL_LOADED a save sends means, and what an
        // OpenCAGE from before this sends - both keep the level that is loaded.
        public bool level_reload = false;

        // OpenCAGE -> Level Viewer, on the LEVEL_LOADED a viewer that has just connected gets (it was started again, or its
        // socket came back): the composite the editor's hierarchy starts from - the one it has open, or the one a stepped-into
        // path begins at - for the load to build instead of the level's root. 0 (every other LEVEL_LOADED, which can be sent
        // while the editor still shows the last level, and an OpenCAGE from before this) builds the root, as before.
        public uint level_scene_root = 0;

        // Level Viewer -> OpenCAGE, on VIEWPORT_CONTEXT_MENU: where the right click landed, as a 0-1 fraction
        // of the viewport (like drop_viewport_x/y - the two sides need not share DPI). OpenCAGE puts it through
        // the panel the viewer is embedded in, whose coordinates are the only ones its menu can be placed in.
        public float context_menu_viewport_x = 0f;
        public float context_menu_viewport_y = 0f;

        // With it: which entries have anything to act on, as the viewer sees it - the rest are greyed out.
        // `has_selection` is Copy, Duplicate, Delete and Deselect All; `can_paste` says there is a composite
        // to paste into (OpenCAGE knows for itself whether its clipboard holds anything).
        public bool context_menu_has_selection = false;
        public bool context_menu_can_paste = false;
        public bool context_menu_can_focus = false;
        public bool context_menu_can_snap_to_floor = false;
        public bool context_menu_can_hide = false;
        public bool context_menu_can_unhide_all = false;
        public bool context_menu_can_step_into = false;
        public bool context_menu_can_select_parent = false;

        // With it: the focus entry frames all the geometry rather than the selection, as Z does with nothing selected
        // in the viewport - so OpenCAGE names it for that. False from a viewer before this, which greyed it out instead.
        public bool context_menu_focus_frames_all = false;

        // OpenCAGE -> Level Viewer, on VIEWPORT_ACTION: which action (a ViewportAction). 0 = none, which is
        // also what a packet from before this carries.
        public int viewport_action = 0;

        // OpenCAGE -> Level Viewer, on VIEWPORT_DROP_REQUEST: a function type (a FunctionType, as a number) was
        // dropped on the viewport out of the entity palette, rather than a composite out of the browser. Placed
        // exactly as a composite drop is, and answered with the same ENTITY_CREATE_REQUEST, carrying it as
        // `entity_function` - and echoed here, since a palette drop admits any function that has a position
        // where a creation-mode click admits only the types the viewer previews, and OpenCAGE has to know which
        // it is answering. 0 = not a palette drop, which is also what a packet from before this carries; a viewer
        // from before this finds no composite to instance and lets the drop do nothing.
        public uint drop_function_type = 0;

        // Every entity the packet is about when it is about several, `entity` among them. Level Viewer ->
        // OpenCAGE, on ENTITY_ALIAS_RELEASED: the deep-select aliases let go of at once - a box's worth, abandoned
        // together by the click that replaced them - which OpenCAGE judges and deletes as one set, where a packet
        // per alias cost it a pass over the level's saved flowgraph layouts each. OpenCAGE -> Level Viewer, on
        // ENTITY_DELETED: the set that deletion took out, which the viewer removes as one batch, where a packet
        // per alias was 6 ms to build and send each. Empty means just `entity`, which is also what either side
        // from before this sends.
        public List<uint> batch_entities = new List<uint>();

        // Composite previews (COMPOSITE_PREVIEW_CAPTURE_REQUEST / COMPOSITE_PREVIEW_CAPTURED): which composites,
        // where the PNGs go, how big, whether to leave existing files be, and the outcome per composite. A packet
        // from before this carries none of it, which the viewer reads as nothing asked for.
        public uint preview_request_id = 0;
        public List<uint> preview_composites = new List<uint>();
        public string preview_output_dir = "";
        public int preview_size = 0;
        public bool preview_skip_existing = false;
        public List<CompositePreviewResult> preview_results = new List<CompositePreviewResult>();

        // OpenCAGE -> Level Viewer, on COMPOSITE_PREVIEW_CAPTURE_REQUEST: each composite is captured as it looks opened on
        // its own (populated as the root, not an instance inside the level), so the batch rebuilds the scene for every
        // composite it previews and, when this is true, puts the composite that was on screen back afterwards, camera
        // and all. OpenCAGE never says otherwise; the one-off capture run over every level says false, since its viewer
        // is closed straight after. True is also what a packet from before this carries.
        public bool preview_restore_view = true;

        // OpenCAGE -> Level Viewer, as a setting (carried like the others by SETTINGS_CHANGED and every generic packet):
        // send VIEWER_CAMERA_POSE while true - OpenCAGE turns it on while the game's camera is following the viewport.
        // False is also what a packet from before this carries, so nothing is streamed unless asked for.
        public bool stream_camera_pose = false;

        // OpenCAGE -> Level Viewer, as a setting like the one above: the viewport camera follows the GAME's camera (LiveLink
        // Camera: "Sync game camera to viewport"). While true the viewer takes no camera control of its own - no flying,
        // looking, focusing or framing - and puts its camera wherever each VIEWPORT_SET_CAMERA says, field of view
        // included; set false, its own controls and field of view come back. On the false-to-true edge the viewer answers
        // with one VIEWER_CAMERA_POSE, which tells OpenCAGE this viewer can follow (one from before this never answers).
        public bool camera_follows_game = false;

        // Level Viewer -> OpenCAGE, on VIEWER_CAMERA_POSE: the viewport camera in the game's world space (CATHODE's axes:
        // Godot's with Z negated) - its position, the unit vectors it looks along and has as up, and its vertical field
        // of view in degrees - and whether the viewer is showing the level root (so the pose is in world space at all).
        // OpenCAGE -> Level Viewer, on VIEWPORT_SET_CAMERA: where to put the camera (position, forward, up); camera_fov is
        // applied too while camera_follows_game (and is 0 otherwise, which leaves the viewer's own).
        public System.Numerics.Vector3 camera_position = new System.Numerics.Vector3(0, 0, 0);
        public System.Numerics.Vector3 camera_forward = new System.Numerics.Vector3(0, 0, 1);
        public System.Numerics.Vector3 camera_up = new System.Numerics.Vector3(0, 1, 0);
        public float camera_fov = 0;
        public bool camera_in_level_space = false;
        // ... and which level that is (its root composite, as a number): OpenCAGE and the viewer load a new level each in
        // their own time, so a pose is only passed on to the game for the level OpenCAGE has open. 0 = not in level space,
        // or a viewer from before this (taken as the level OpenCAGE has open).
        public uint camera_level_root = 0;

        // OpenCAGE -> Level Viewer, as a setting like the ones above: the viewport is measuring (the toolbar's Measure) - a
        // left click puts down a point of a ruler on the level's geometry instead of selecting, and two points show the
        // distance between them. Level Viewer -> OpenCAGE, on VIEWPORT_MODE_CHANGED: whether it still is (Escape stops it
        // in the viewport). False is also what either side from before this sends, so an older viewer never measures.
        public bool measure_mode = false;

        // The spline editor's Edit in Viewport (SPLINE_EDIT and the SPLINE_EDIT_* replies). OpenCAGE -> Level Viewer: whether
        // the mode is on, the SplinePath it is editing (the viewer edits it where it is selected, which is the placement the
        // user is looking at), the editor's WORKING points in the same Cathode space the points parameter stores them in,
        // whether the spline loops, and the point the editor has selected (-1 = none). The whole spline travels every time,
        // like ANIMATION_PREVIEW's set. Level Viewer -> OpenCAGE: spline_edit_selected is the point a reply is about, and a
        // move carries that one point in spline_edit_points. Off and empty is what a packet from before this carries.
        public bool spline_edit_active = false;
        public uint spline_edit_entity = 0;
        public List<SplineEditPoint> spline_edit_points = new List<SplineEditPoint>();
        public bool spline_edit_loop = false;
        public int spline_edit_selected = -1;

        // VIEWPORT_QUERY, and the VIEWER_CAMERA_POSE that answers it. OpenCAGE -> Level Viewer: the query's id (never 0), the points to
        // pick (each [x, y], a 0-1 fraction of the viewport like a drop's) and the rays to cast. Level Viewer -> OpenCAGE: the id again,
        // with the camera in the usual camera_* fields, a result per point and then per ray, the composite the scene was built from (its
        // ShortGuid as a number: the pose and the results are in its space), the viewport's size in pixels, and why it could not answer
        // ("" when it could - no scene loaded, say, or composite previews being taken). A streamed pose carries id 0, which is also what
        // a viewer from before this sends.
        public uint viewport_query_id = 0;
        public List<float[]> viewport_pick_points = null;
        public List<ViewportPickRay> viewport_pick_rays = null;
        public List<ViewportPickResult> viewport_pick_results = null;
        public uint camera_scene_composite = 0;
        public int viewport_width = 0;
        public int viewport_height = 0;
        public string viewport_query_error = "";

        // OpenCAGE -> Level Viewer, on VIEWPORT_SET_CAMERA while the camera does not follow the game's: look through the entity at this
        // instance path (from the composite the scene was built from, the entity last) - from where it is drawn now, an Animation Mode
        // pose included, looking along its +Z - rather than from camera_position/forward/up, which carry OpenCAGE's own working-out of
        // the same pose for a viewer from before this. With camera_look_through_follow the camera stays on the entity as it moves, until
        // anything else moves the camera. Null looks through nothing, which is also what a packet from before this carries.
        // camera_fov, on the same packet: above 0 sets the vertical field of view (degrees) until the camera is next moved by anything
        // but OpenCAGE, below 0 puts the viewer's own back, 0 leaves it (as a packet from before this always did).
        public List<uint> camera_look_through = null;
        public bool camera_look_through_follow = false;

        // Level Viewer -> OpenCAGE, on ENTITY_SELECTED (and the packets that carry a selection along with them): when the click or key
        // that made the selection was handled, in GetTickCount milliseconds (Environment.TickCount) - the clock OpenCAGE times its own
        // selections by. A pick made before the user's latest selection in OpenCAGE that only arrives after it is left alone, so the
        // last thing clicked wins wherever it was clicked. 0, which a viewer from before this sends, is always taken.
        public uint selection_input_tick = 0;

        // BRUSH_EDIT and BRUSH_EDIT_RESIZED. The brush entity (in `composite`), its bounds in its own Cathode space (min and max
        // corners, [x, y, z]), its kind (0 box: six face handles; 1 plane: four edge handles, its height unused), and for a resize
        // the face moved (box: 0 +X, 1 -X, 2 +Y, 3 -Y, 4 +Z, 5 -Z; plane: 0 +X, 1 -X, 4 +Z, 5 -Z). Off and empty is what a packet
        // from before this carries.
        public bool brush_edit_active = false;
        public uint brush_edit_entity = 0;
        public float[] brush_edit_min = null;
        public float[] brush_edit_max = null;
        public int brush_edit_kind = 0;
        public int brush_edit_face = -1;

        // A mesh brush (brush_edit_kind 2, BRUSH_EDIT and BRUSH_EDIT_VERTICES): its vertices in its own Cathode space, [x, y, z] after
        // one another; its edges as vertex index pairs, for the wire drawn over it (BRUSH_EDIT only); and the vertex a drag moved
        // (BRUSH_EDIT_VERTICES). A viewer from before this has no kind 2 and shows no handles for it.
        public float[] brush_edit_vertices = null;
        public int[] brush_edit_edges = null;
        public int brush_edit_vertex = -1;

        // COMPOSITE_MARKUP: every composite with markup and its triangles, in the composite's own Cathode space. Null on any other packet.
        public List<SyncedCompositeMarkup> composite_markup = null;
    }

    /// <summary>One point of a spline being edited in the viewport: a position and a rotation (degrees), in Cathode space.</summary>
    public class SplineEditPoint
    {
        public float[] position = new float[3];
        public float[] rotation = new float[3];
    }
}
