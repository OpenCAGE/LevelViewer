using CATHODE;
using OpenCAGE.UnityConnection;
using Godot;
using System;
using System.Collections.Generic;
using NavigationMesh = CATHODE.NavigationMesh; //Godot has a NavigationMesh of its own
using Level = CathodeLib.Level;

//The two state indices and their display options travel together from the
//connection thread, including when the viewport is rebuilding the scene.
public readonly record struct StateInfoDisplay(int NavMeshState, int CoverState,
	bool NavMeshMetadata, bool CoverMetadata, bool HideBackstage, int MetadataRange)
{
	public static readonly StateInfoDisplay Off = new(-1, -1, false, false, false, LevelViewerViewportDefinitions.DefaultMetadataRange);

	public StateInfoDisplay(OpenCAGE.UnityConnection.Packet packet) : this(
		packet.show_navmesh_state, packet.show_cover_state, packet.show_navmesh_metadata,
		packet.show_cover_metadata, packet.hide_backstage_navmesh,
		LevelViewerViewportDefinitions.NormalizeMetadataRange(packet.metadata_range)) { }
}

/// <summary>
/// Draws a level state's generated navigation data: the Detour navmesh from STATE_x/NAV_MESH, and the
/// cover segments from STATE_x/COVER.
///
/// Both are rebuilt by an instanced save, and the viewer re-reads the level when it repopulates, so
/// nothing is cached across a reload - the overlay is rebuilt from whatever is on disk at that point.
/// </summary>
public partial class StateInfoOverlay : Node3D
{
	private static readonly Color NavMeshColour = new Color(0.25f, 0.75f, 1f, 0.55f);
	private static readonly Color BackstageColour = new Color(0.69f, 0.38f, 1f, 0.6f);
	private static readonly Color EnabledBarrierColour = new Color(0.19f, 0.93f, 0.43f, 0.65f);
	private static readonly Color DisabledBarrierColour = new Color(1f, 0.22f, 0.19f, 0.65f);
	private static readonly Color NavMeshEdgeColour = new Color(0.1f, 0.35f, 0.6f, 0.9f);
	private static readonly Color CoverColour = new Color(1f, 0.65f, 0.15f, 0.6f);

	private LevelContent _content;
	private Node3D _navMeshRoot;
	private Node3D _coverRoot;
	private StateInfoDisplay _display = StateInfoDisplay.Off;

	public void Setup(LevelContent content)
	{
		_content = content;
		_display = StateInfoDisplay.Off;
		Visible = false;
		HideLabels();
		SetProcess(false);
		ClearNavMesh();
		ClearCover();
	}

	/// <summary>
	/// Draw the requested states again from whatever the level holds now, even though they are the
	/// states already drawn - the data behind them was re-read after a save.
	/// </summary>
	public void Rebuild(StateInfoDisplay display)
	{
		Setup(_content);
		Apply(display);
	}

	/// <summary>Show the requested states, building each the first time it's asked for.</summary>
	public void Apply(StateInfoDisplay display)
	{
		if (_display == display)
			return;

		StateInfoDisplay previous = _display;
		//Different states can share a marker index and position but have different flags.
		if (display.NavMeshState != previous.NavMeshState || display.CoverState != previous.CoverState)
			Array.Clear(_shown);
		_display = display;
		int navMeshState = display.NavMeshState;
		int coverState = display.CoverState;
		if (navMeshState != previous.NavMeshState || display.HideBackstage != previous.HideBackstage)
		{
			ClearNavMesh();
			if (navMeshState >= 0)
				BuildNavMesh(navMeshState);
		}

		if (coverState != previous.CoverState)
		{
			ClearCover();
			if (coverState >= 0)
				BuildCover(coverState);
		}

		Visible = navMeshState >= 0 || coverState >= 0;
		//The text switches only affect layout. Keep the other overlay's anchors
		//and redraw immediately, even if the camera and viewport are idle.
		bool labels = (display.NavMeshMetadata && _navLabels.Count > 0)
			|| (display.CoverMetadata && _coverLabels.Count > 0);
		SetProcess(labels);
		if (!labels)
			HideLabels();
		else
		{
			_lastSize = Vector2.Zero;
			_refreshIn = 0;
			if (IsInsideTree()) RefreshLabels();
		}
	}

	private void ClearNavMesh()
	{
		if (_navMeshRoot != null && GodotObject.IsInstanceValid(_navMeshRoot))
			_navMeshRoot.QueueFree();
		_navMeshRoot = null;
		_navLabels.Clear();
	}

	private void ClearCover()
	{
		if (_coverRoot != null && GodotObject.IsInstanceValid(_coverRoot))
			_coverRoot.QueueFree();
		_coverRoot = null;
		_coverLabels.Clear();
	}

	private Level.State GetState(int index)
	{
		List<Level.State> states = _content?.Level?.StateResources;
		if (states == null || index < 0 || index >= states.Count)
			return null;
		return states[index];
	}

	#region Navmesh

	private void BuildNavMesh(int stateIndex)
	{
		NavigationMesh navMesh = GetState(stateIndex)?.NavMesh;
		if (navMesh == null || !navMesh.Loaded || navMesh.Polygons == null || navMesh.DetailMeshes == null)
		{
			ViewerLog.Print("[StateInfo] State " + stateIndex + " has no navmesh to draw.");
			return;
		}

		List<Vector3> positions = new List<Vector3>();
		List<int> indices = new List<int>();
		var colours = new List<Color>();
		BuildDetourTriangles(navMesh, positions, indices, colours);

		if (indices.Count == 0)
		{
			ViewerLog.Print("[StateInfo] State " + stateIndex + " navmesh produced no triangles.");
			return;
		}

		_navMeshRoot = new Node3D { Name = "NavMesh_" + stateIndex };
		AddChild(_navMeshRoot);

		var fill = BuildOverlayMaterial(Colors.White, transparent: true);
		fill.VertexColorUseAsAlbedo = true;
		fill.VertexColorIsSrgb = true;
		MeshInstance3D surface = new MeshInstance3D
		{
			Name = "Surface",
			Mesh = BuildTriangleMesh(positions, indices, colours),
			MaterialOverride = fill,
		};
		LevelViewerMeshUtil.ConfigureMeshInstance(surface);
		_navMeshRoot.AddChild(surface);

		MeshInstance3D wire = new MeshInstance3D
		{
			Name = "Edges",
			Mesh = BuildWireMesh(positions, indices),
			MaterialOverride = BuildOverlayMaterial(NavMeshEdgeColour, transparent: false),
		};
		LevelViewerMeshUtil.ConfigureMeshInstance(wire);
		_navMeshRoot.AddChild(wire);

		ViewerLog.Print("[StateInfo] Navmesh state " + stateIndex + ": " + (indices.Count / 3) + " triangles.");
	}

	/// <summary>
	/// Detour stores a coarse polygon plus a detail sub-mesh per polygon. A detail triangle indexes the
	/// polygon's own verts when the index is below its vertex count, and the detail vertex pool above it.
	/// </summary>
	private void BuildDetourTriangles(NavigationMesh navMesh, List<Vector3> positions, List<int> indices, List<Color> colours)
	{
		int polyCount = Math.Min(navMesh.Polygons.Length, navMesh.DetailMeshes.Length);
		for (int p = 0; p < polyCount; p++)
		{
			NavigationMesh.dtPoly poly = navMesh.Polygons[p];
			NavigationMesh.dtPolyDetail detail = navMesh.DetailMeshes[p];
			if (poly.verts == null)
				continue;

			//Markup is a bit mask, despite GetMarkupFlags returning an enum of bit indices.
			bool backstage = ((uint)poly.area.GetMarkupFlags() & (uint)NavigationMesh.NavMeshAreaTypeFlags.BackstageFlag) != 0;
			if (backstage && _display.HideBackstage)
				continue;

			Color colour = backstage ? BackstageColour : NavMeshColour;
			if (poly.area.GetId() != 0)
				colour = poly.area.GetIsEnabled() ? EnabledBarrierColour : DisabledBarrierColour;
			int first = positions.Count;
			for (int t = 0; t < detail.triCount; t++)
			{
				int triangleOffset = (detail.triBase + t) * 4;
				if (triangleOffset + 2 >= navMesh.DetailIndices.Length)
					break;

				int start = positions.Count;
				bool valid = true;
				for (int corner = 0; corner < 3; corner++)
				{
					int local = navMesh.DetailIndices[triangleOffset + corner];
					Vector3 point;
					if (local < poly.vertCount)
					{
						int vertexIndex = poly.verts[local];
						if (vertexIndex < 0 || vertexIndex >= navMesh.Vertices.Length)
						{
							valid = false;
							break;
						}
						point = navMesh.Vertices[vertexIndex];
					}
					else
					{
						int detailIndex = detail.vertBase + (local - poly.vertCount);
						if (detailIndex < 0 || detailIndex >= navMesh.DetailVertices.Length)
						{
							valid = false;
							break;
						}
						point = navMesh.DetailVertices[detailIndex];
					}

					positions.Add(CathodeCoordinates.PositionToGodot(point));
				}

				if (!valid)
				{
					positions.RemoveRange(start, positions.Count - start);
					continue;
				}

				indices.Add(start);
				indices.Add(start + 1);
				indices.Add(start + 2);
				colours.Add(colour);
				colours.Add(colour);
				colours.Add(colour);
			}

			if (positions.Count > first)
			{
				Vector3 centre = Vector3.Zero;
				for (int i = first; i < positions.Count; i++)
					centre += positions[i];
				centre /= positions.Count - first;
				_navLabels.Add(new Marker(centre + Vector3.Up * 0.12f, p, false));
			}
		}
	}

	#endregion

	#region Cover

	private void BuildCover(int stateIndex)
	{
		Cover cover = GetState(stateIndex)?.Cover;
		if (cover == null || !cover.Loaded || cover.Entries.Count == 0)
		{
			ViewerLog.Print("[StateInfo] State " + stateIndex + " has no cover to draw.");
			return;
		}

		//Each segment is a wall run from Left to Right, standing Height tall
		List<Vector3> positions = new List<Vector3>();
		List<int> indices = new List<int>();

		for (int i = 0; i < cover.Entries.Count; i++)
		{
			Cover.CoverSegment segment = cover.Entries[i];
			float height = segment.Height <= 0f ? 1f : segment.Height;

			Vector3 left = CathodeCoordinates.PositionToGodot(segment.Left);
			Vector3 right = CathodeCoordinates.PositionToGodot(segment.Right);
			Vector3 up = new Vector3(0f, height, 0f);

			_coverLabels.Add(new Marker((left + right) * 0.5f + up * 0.6f, i, true));

			int start = positions.Count;
			positions.Add(left);
			positions.Add(right);
			positions.Add(right + up);
			positions.Add(left + up);

			//Two triangles per quad, wound both ways so the run reads from either side
			indices.Add(start); indices.Add(start + 1); indices.Add(start + 2);
			indices.Add(start); indices.Add(start + 2); indices.Add(start + 3);
			indices.Add(start); indices.Add(start + 2); indices.Add(start + 1);
			indices.Add(start); indices.Add(start + 3); indices.Add(start + 2);
		}

		if (indices.Count == 0)
			return;

		_coverRoot = new Node3D { Name = "Cover_" + stateIndex };
		AddChild(_coverRoot);

		MeshInstance3D mesh = new MeshInstance3D
		{
			Name = "Segments",
			Mesh = BuildTriangleMesh(positions, indices),
			MaterialOverride = BuildOverlayMaterial(CoverColour, transparent: true),
		};
		LevelViewerMeshUtil.ConfigureMeshInstance(mesh);
		_coverRoot.AddChild(mesh);

		ViewerLog.Print("[StateInfo] Cover state " + stateIndex + ": " + cover.Entries.Count + " segments.");
	}

	#endregion

	#region In-world metadata

	//Keep only anchors for the full level. Reuse a small set of camera-facing
	//labels for the highest-priority pieces, even with unlimited range.
	private readonly record struct Marker(Vector3 Position, int Index, bool Cover);
	private readonly List<Marker> _navLabels = new();
	private readonly List<Marker> _coverLabels = new();
	private readonly List<(float Score, Marker Marker)> _candidates = new();
	private readonly List<Label3D> _labels = new();
	private FontVariation _metadataFont;
	private const int MaxLabels = 64;
	private readonly Marker?[] _shown = new Marker?[MaxLabels];
	private double _refreshIn;
	private Transform3D _lastView;
	private Projection _lastProjection;
	private Vector2 _lastSize;

	private void HideLabels()
	{
		foreach (Label3D label in _labels)
			label.Visible = false;
		_lastSize = Vector2.Zero;
		_refreshIn = 0;
	}

	public override void _Process(double delta)
	{
		_refreshIn -= delta;
		if (_refreshIn > 0 || !IsVisibleInTree())
			return;
		_refreshIn = 0.1;
		RefreshLabels();
	}

	private void RefreshLabels()
	{
		Camera3D camera = GetViewport().GetCamera3D();
		if (camera == null)
			return;

		Transform3D transform = GlobalTransform;
		Transform3D view = transform.AffineInverse() * camera.GlobalTransform;
		Vector2 size = camera.GetViewport().GetVisibleRect().Size;
		Projection projection = camera.GetCameraProjection();
		if (_lastSize == size && _lastView == view && _lastProjection == projection)
			return;
		_lastSize = size;
		_lastView = view;
		_lastProjection = projection;
		Vector3 eye = view.Origin;
		Vector2 centre = size * 0.5f;
		float rangeSquared = _display.MetadataRange == LevelViewerViewportDefinitions.UnlimitedMetadataRange
			? float.PositiveInfinity : _display.MetadataRange * _display.MetadataRange;
		_candidates.Clear();
		if (_display.NavMeshMetadata) Collect(_navLabels);
		if (_display.CoverMetadata) Collect(_coverLabels);

		//FixedSize compensates for depth. Convert font pixels to world units
		//at unit depth as the embedded viewport or field of view changes.
		if (size.Y <= 0 || projection.Y.Y == 0) return;
		float pixelSize = 2f / (size.Y * Mathf.Abs(projection.Y.Y));

		void Collect(List<Marker> markers)
		{
			foreach (Marker marker in markers)
			{
				float distance = eye.DistanceSquaredTo(marker.Position);
				if (distance > rangeSquared)
					continue;
				Vector3 world = transform * marker.Position;
				if (!camera.IsPositionInFrustum(world))
					continue;
				Vector2 screen = camera.UnprojectPosition(world);
				//Aiming at a small piece should give its label priority over its neighbours.
				float score = screen.DistanceSquaredTo(centre) + distance * 25f;
				_candidates.Add((score, marker));
			}
		}

		_candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
		int count = Math.Min(MaxLabels, _candidates.Count);
		for (int slot = 0; slot < count; slot++)
		{
			if (slot == _labels.Count)
			{
				var label = new Label3D
				{
					Visible = false,
					Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
					FixedSize = true,
					//Keep nearby metadata legible through walls and transparent surfaces.
					NoDepthTest = true,
					OutlineRenderPriority = 126,
					RenderPriority = 127,
					Font = _metadataFont ??= new FontVariation
					{
						BaseFont = ThemeDB.FallbackFont,
						VariationEmbolden = 0.8f,
					},
					FontSize = 12,
					Modulate = Colors.Black,
					OutlineSize = 3,
					OutlineModulate = Colors.White,
				};
				AddChild(label);
				_labels.Add(label);
			}

			Marker marker = _candidates[slot].Marker;
			Label3D current = _labels[slot];
			if (current.PixelSize != pixelSize)
				current.PixelSize = pixelSize;
			if (!current.Visible || _shown[slot] != marker)
			{
				_shown[slot] = marker;
				current.Position = marker.Position;
				current.Text = marker.Cover
					? CoverText(GetState(_display.CoverState).Cover.Entries[marker.Index])
					: NavText(marker.Index, GetState(_display.NavMeshState).NavMesh.Polygons[marker.Index].area);
				current.Visible = true;
			}
		}

		for (int i = count; i < _labels.Count; i++)
			_labels[i].Visible = false;
	}

	private static string NavText(int index, NavigationMesh.dt_area_t area)
	{
		uint flags = (uint)area.GetMarkupFlags();
		string type = (flags & (uint)NavigationMesh.NavMeshAreaTypeFlags.BackstageFlag) != 0 ? "Backstage" : "Frontstage";
		if ((flags & (uint)NavigationMesh.NavMeshAreaTypeFlags.ExpensiveFlag) != 0)
			type += " · Expensive";
		string barrier = area.GetId() == 0 ? "" : $"Barrier {area.GetId()} · ";
		string enabled = area.GetIsEnabled() ? "Enabled" : "Disabled";
		return $"Poly {index} · {type}\n{barrier}{enabled} · {area.GetHeightLimitedAmount()}\nAccess {area.GetAdmittanceFlags()} · Flags 0x{flags:X}";
	}

	private static string CoverText(Cover.CoverSegment segment)
	{
		int flags = segment.Flags;
		string height = (flags & Cover.CoverSegment.IsLowCoverBit) != 0 ? "Low" : "High";
		var peek = new List<string>(3);
		if ((flags & Cover.CoverSegment.LeftPeekBit) != 0) peek.Add("left");
		if ((flags & Cover.CoverSegment.RightPeekBit) != 0) peek.Add("right");
		if ((flags & Cover.CoverSegment.OverPeekBit) != 0) peek.Add("over");
		string directions = peek.Count == 0 ? "none" : string.Join(", ", peek);
		return $"Cover {segment.UID} · {height} · {segment.Height:0.##} m\nPeek {directions}\nSlots {segment.OccupancySlots.Count} · Flags 0x{flags:X}";
	}

	#endregion

	#region Mesh helpers

	private static ArrayMesh BuildTriangleMesh(List<Vector3> positions, List<int> indices, List<Color> colours = null)
	{
		using Godot.Collections.Array surface = new Godot.Collections.Array(); //alive across the native call - see CollisionMeshOverlay.BuildMesh
		surface.Resize((int)Mesh.ArrayType.Max);
		surface[(int)Mesh.ArrayType.Vertex] = positions.ToArray();
		surface[(int)Mesh.ArrayType.Index] = indices.ToArray();
		if (colours != null)
			surface[(int)Mesh.ArrayType.Color] = colours.ToArray();

		ArrayMesh mesh = new ArrayMesh();
		LevelViewerMeshUtil.AddSurface(mesh, Mesh.PrimitiveType.Triangles, surface);
		return mesh;
	}

	/// <summary>Triangle outlines, so individual navmesh polys stay readable against the floor.</summary>
	private static ArrayMesh BuildWireMesh(List<Vector3> positions, List<int> indices)
	{
		List<int> lines = new List<int>(indices.Count * 2);
		for (int i = 0; i + 2 < indices.Count; i += 3)
		{
			lines.Add(indices[i]); lines.Add(indices[i + 1]);
			lines.Add(indices[i + 1]); lines.Add(indices[i + 2]);
			lines.Add(indices[i + 2]); lines.Add(indices[i]);
		}

		using Godot.Collections.Array surface = new Godot.Collections.Array(); //alive across the native call - see CollisionMeshOverlay.BuildMesh
		surface.Resize((int)Mesh.ArrayType.Max);
		surface[(int)Mesh.ArrayType.Vertex] = positions.ToArray();
		surface[(int)Mesh.ArrayType.Index] = lines.ToArray();

		ArrayMesh mesh = new ArrayMesh();
		LevelViewerMeshUtil.AddSurface(mesh, Mesh.PrimitiveType.Lines, surface);
		return mesh;
	}

	private static StandardMaterial3D BuildOverlayMaterial(Color colour, bool transparent)
	{
		return new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			AlbedoColor = colour,
			CullMode = BaseMaterial3D.CullModeEnum.Disabled,
			Transparency = transparent ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled,
			//Sits on top of the floor it was baked against, which would otherwise z-fight
			NoDepthTest = false,
			RenderPriority = 1,
		};
	}

	#endregion
}
