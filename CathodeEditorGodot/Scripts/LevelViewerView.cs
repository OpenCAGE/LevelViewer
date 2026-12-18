using Godot;
using System;

/// <summary>
/// Frames the runtime camera (and editor 3D view when running from the editor) onto loaded level content.
/// Unity's Scene view auto-frames via SceneView.FrameLastActiveSceneView; Godot splits editor vs game viewports.
/// </summary>
public static class LevelViewerView
{
	//A StringName, not a string: only ever handed to AddToGroup, and a string there is a temporary the
	//binding passes to the engine with nothing keeping it alive (see LevelViewerPick).
	public static readonly StringName ContentGroup = new StringName("level_viewer_content");

	public static bool TryComputeGlobalAabb(Node3D root, out Aabb bounds)
	{
		bounds = new Aabb();
		if (root == null || !GodotObject.IsInstanceValid(root))
			return false;

		bool hasBounds = false;
		AccumulateAabb(root, ref bounds, ref hasBounds, false, out _);
		return hasBounds && bounds.HasVolume();
	}

	private static void AccumulateAabb(Node root, ref Aabb bounds, ref bool hasBounds, bool selection, out Vector3 facing)
	{
		facing = Vector3.Zero;
		if (root == null)
			return;

		var pending = new System.Collections.Generic.Stack<Node>();
		pending.Push(root);
		while (pending.Count > 0)
		{
			Node node = pending.Pop();
			if (node == null || !GodotObject.IsInstanceValid(node))
				continue;

			if (node is VisualInstance3D visual
				&& TryGetGlobalVisualAabb(visual, out Aabb global))
			{
				bounds = hasBounds ? bounds.Merge(global) : global;
				hasBounds = true;
				if (selection && visual is MeshInstance3D instance && instance.IsVisibleInTree()
					&& instance.Mesh is Mesh mesh && mesh.HasMeta(ParsedMeshSurface.FacingKey))
				{
					Basis basis = instance.GlobalTransform.Basis;
					float determinant = basis.Determinant();
					if (Mathf.Abs(determinant) > 1e-10f)
						facing += basis.Inverse().Transposed() * mesh.GetMeta(ParsedMeshSurface.FacingKey).AsVector3() * Mathf.Abs(determinant);
				}
			}

			//By index: GetChildren() is a native array per node, and this walks whole levels when framing
			int childCount = node.GetChildCount();
			for (int i = 0; i < childCount; i++)
				pending.Push(node.GetChild(i));
		}
	}

	private static bool TryGetGlobalVisualAabb(VisualInstance3D visual, out Aabb global)
	{
		global = default;
		if (!GodotObject.IsInstanceValid(visual) || !visual.IsInsideTree())
			return false;

		if (!TryGetLocalVisualAabb(visual, out Aabb local))
			return false;

		try
		{
			global = visual.GlobalTransform * local;
		}
		catch
		{
			return false;
		}

		return IsUsableAabb(global);
	}

	private static bool TryGetLocalVisualAabb(VisualInstance3D visual, out Aabb local)
	{
		local = default;
		try
		{
			if (visual is MeshInstance3D meshInstance)
			{
				Mesh mesh = meshInstance.Mesh;
				if (mesh == null || !GodotObject.IsInstanceValid(mesh))
					return false;

				local = mesh.GetAabb();
			}
			else
			{
				local = visual.GetAabb();
			}
		}
		catch
		{
			return false;
		}

		return IsUsableAabb(local);
	}

	private static bool IsUsableAabb(Aabb aabb)
	{
		try
		{
			if (!aabb.HasSurface())
				return false;

			Vector3 position = aabb.Position;
			Vector3 size = aabb.Size;
			if (size.LengthSquared() <= 0.000001f)
				return false;

			return Mathf.IsFinite(position.X) && Mathf.IsFinite(position.Y) && Mathf.IsFinite(position.Z)
				&& Mathf.IsFinite(size.X) && Mathf.IsFinite(size.Y) && Mathf.IsFinite(size.Z);
		}
		catch
		{
			return false;
		}
	}

	public static void FrameRuntimeCamera(Node3D contentRoot, Camera3D camera = null)
	{
		if (!TryComputeGlobalAabb(contentRoot, out Aabb bounds))
			return;

		if (camera == null || !GodotObject.IsInstanceValid(camera))
			camera = contentRoot.GetViewport()?.GetCamera3D();

		if (camera == null || !GodotObject.IsInstanceValid(camera))
			return;

		ApplyCameraToBounds(camera, bounds, 2.8f, 4f, 500000f);
	}

	public static void FrameRuntimeCameraOnNode(Node3D target, Camera3D camera = null)
	{
		FrameRuntimeCameraClose(target, camera, distanceScale: 2.8f, minDistance: 4f, maxDistance: 500000f);
	}

	/// <summary>
	/// Places the camera slightly above and behind a world-space point (used for initial composite framing).
	/// </summary>
	public static void FrameRuntimeCameraOnPoint(
		Vector3 focusPoint,
		Camera3D camera = null,
		float distance = 12f,
		float minDistance = 4f,
		float maxDistance = 64f)
	{
		if (camera == null || !GodotObject.IsInstanceValid(camera))
			return;

		distance = Mathf.Clamp(distance, minDistance, maxDistance);
		Vector3 viewOffset = new Vector3(0.85f, 0.55f, 0.85f).Normalized() * distance;
		camera.GlobalPosition = focusPoint + viewOffset;
		camera.LookAt(focusPoint, Vector3.Up);
		camera.Near = 0.05f;
		camera.Far = Mathf.Max(distance * 50f, 50000f);

		if (camera is LevelViewerCamera viewerCamera)
			viewerCamera.SyncAnglesFromTransform();
	}

	/// <summary>Move the game camera to a close, entity-focused view (selection / focus).</summary>
	public static void FrameRuntimeCameraClose(
		Node3D target,
		Camera3D camera = null,
		float distanceScale = 1.35f,
		float minDistance = 1.5f,
		float maxDistance = 64f)
	{
		if (target == null || !GodotObject.IsInstanceValid(target))
			return;

		Aabb bounds = new Aabb(target.GlobalPosition, Vector3.One);
		bool measured = false;
		Aabb subtree = default;
		AccumulateAabb(target, ref subtree, ref measured, true, out Vector3 facing);
		if (measured)
			bounds = subtree;

		if (camera == null || !GodotObject.IsInstanceValid(camera))
			camera = target.GetViewport()?.GetCamera3D();

		if (camera == null || !GodotObject.IsInstanceValid(camera))
			return;

		if (measured && (facing.LengthSquared() > 1e-14f || bounds.Size.Length() < minDistance))
		{
			Vector3 offset = facing.LengthSquared() > 1e-14f ? facing : camera.GlobalPosition - bounds.GetCenter();
			if (offset.LengthSquared() < 1e-14f)
				offset = camera.GlobalTransform.Basis.Z;
			offset = offset.Normalized();
			//Avoid looking parallel to the up vector.
			if (Mathf.Abs(offset.Y) > 0.999f)
				offset = (offset + Vector3.Back * 0.08f).Normalized();

			Vector2 size = camera.GetViewport().GetVisibleRect().Size;
			float aspect = size.Y > 0 ? size.X / size.Y : 1f;
			float halfFov = Mathf.DegToRad(camera.Fov) * 0.5f;
			float narrow = Mathf.Atan(Mathf.Tan(halfFov) * Mathf.Min(1f, aspect));
			float radius = bounds.Size.Length() * 0.5f;
			float distance = Mathf.Clamp(radius * distanceScale / Mathf.Sin(narrow), 0.02f, maxDistance);
			camera.Near = Mathf.Min(0.05f, distance * 0.1f);
			camera.GlobalPosition = bounds.GetCenter() + offset * distance;
			camera.LookAt(bounds.GetCenter(), Vector3.Up);
			if (camera is LevelViewerCamera viewer)
				viewer.SyncAnglesFromTransform();
			return;
		}

		ApplyCameraToBounds(camera, bounds, distanceScale, minDistance, maxDistance);
	}

	/// <summary>
	/// Back the camera off along <paramref name="viewDirection"/> until all of <paramref name="bounds"/> is in view (the
	/// sphere around it, inside the narrower of the two fields of view), looking at its centre. No distance limit: this is
	/// for framing a whole level. <paramref name="verticalFovDegrees"/> is the camera's vertical field of view.
	/// </summary>
	public static void FrameRuntimeCameraToFit(Camera3D camera, Aabb bounds, Vector3 viewDirection, float verticalFovDegrees)
	{
		if (camera == null || !GodotObject.IsInstanceValid(camera))
			return;

		Vector3 center = bounds.GetCenter();
		float radius = Mathf.Max(bounds.Size.Length() * 0.5f, 0.5f);

		float verticalHalfFov = Mathf.DegToRad(Mathf.Clamp(verticalFovDegrees, 1f, 179f)) * 0.5f;
		Vector2 viewportSize = camera.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
		float aspect = viewportSize.Y > 0f ? viewportSize.X / viewportSize.Y : 1f;
		float horizontalHalfFov = Mathf.Atan(Mathf.Tan(verticalHalfFov) * aspect);
		float distance = radius / Mathf.Sin(Mathf.Min(verticalHalfFov, horizontalHalfFov));

		if (viewDirection.LengthSquared() < 0.0001f)
			viewDirection = -new Vector3(0.85f, 0.55f, 0.85f);
		camera.GlobalPosition = center - viewDirection.Normalized() * distance;
		camera.LookAt(center, Vector3.Up);
		camera.Near = 0.05f;
		camera.Far = Mathf.Max(distance * 50f, 50000f);

		if (camera is LevelViewerCamera viewerCamera)
			viewerCamera.SyncAnglesFromTransform();
	}

	public static bool TryComputeLocalSubtreeAabb(Node3D root, out Aabb localBounds)
	{
		localBounds = new Aabb();
		if (root == null || !GodotObject.IsInstanceValid(root))
			return false;

		if (!TryComputeGlobalAabb(root, out Aabb globalBounds) || !globalBounds.HasVolume())
			return false;

		Transform3D toLocal = root.GlobalTransform.AffineInverse();
		Vector3 min = toLocal * globalBounds.Position;
		Vector3 max = min;

		Vector3 size = globalBounds.Size;
		Vector3[] corners =
		{
			globalBounds.Position,
			globalBounds.Position + new Vector3(size.X, 0f, 0f),
			globalBounds.Position + new Vector3(0f, size.Y, 0f),
			globalBounds.Position + new Vector3(0f, 0f, size.Z),
			globalBounds.Position + new Vector3(size.X, size.Y, 0f),
			globalBounds.Position + new Vector3(size.X, 0f, size.Z),
			globalBounds.Position + new Vector3(0f, size.Y, size.Z),
			globalBounds.End,
		};

		for (int i = 0; i < corners.Length; i++)
		{
			Vector3 local = toLocal * corners[i];
			min.X = Mathf.Min(min.X, local.X);
			min.Y = Mathf.Min(min.Y, local.Y);
			min.Z = Mathf.Min(min.Z, local.Z);
			max.X = Mathf.Max(max.X, local.X);
			max.Y = Mathf.Max(max.Y, local.Y);
			max.Z = Mathf.Max(max.Z, local.Z);
		}

		localBounds = new Aabb(min, max - min);
		return localBounds.HasVolume();
	}

	private static void ApplyCameraToBounds(
		Camera3D camera,
		Aabb bounds,
		float distanceScale,
		float minDistance,
		float maxDistance)
	{
		Vector3 center = bounds.GetCenter();
		float radius = Mathf.Max(bounds.Size.X, Mathf.Max(bounds.Size.Y, bounds.Size.Z)) * 0.5f;
		float distance = Mathf.Clamp(Mathf.Max(radius * distanceScale, 0.5f), minDistance, maxDistance);

		Vector3 viewOffset = camera.GlobalPosition - center;
		if (viewOffset.LengthSquared() < 0.25f)
			viewOffset = -camera.GlobalTransform.Basis.Z;
		if (viewOffset.LengthSquared() < 0.01f)
			viewOffset = new Vector3(0.85f, 0.55f, 0.85f);

		Vector3 eye = center + viewOffset.Normalized() * distance;
		camera.GlobalPosition = eye;
		camera.LookAt(center, Vector3.Up);
		camera.Near = 0.05f;
		camera.Far = Mathf.Max(distance * 50f, 50000f);

		if (camera is LevelViewerCamera viewerCamera)
			viewerCamera.SyncAnglesFromTransform();
	}

#if TOOLS
	/// <summary>
	/// Selects the runtime node in the editor so the 3D view / Remote tree can frame it (press F).
	/// </summary>
	public static void TryFrameEditorOn(Node3D node)
	{
		// F5 / Play and exported builds: not editor hint — EditorInterface singleton is unavailable.
		if (!Engine.IsEditorHint() || node == null || !GodotObject.IsInstanceValid(node))
			return;

		EditorInterface editor = EditorInterface.Singleton;
		if (editor == null)
			return;

		EditorSelection selection = editor.GetSelection();
		selection.Clear();
		selection.AddNode(node);
		editor.EditNode(node);
	}
#endif

	public static void FrameAll(Node3D contentRoot, Camera3D runtimeCamera, bool focusEditor)
	{
		if (contentRoot == null || !GodotObject.IsInstanceValid(contentRoot))
			return;

		FrameRuntimeCamera(contentRoot, runtimeCamera);

#if TOOLS
		if (focusEditor && Engine.IsEditorHint())
			TryFrameEditorOn(contentRoot);
#endif
	}
}
