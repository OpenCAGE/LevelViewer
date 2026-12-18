using CathodeLib;
using Godot;
using System;
using static CATHODE.Models;

/// <summary>CPU-parsed mesh arrays ready for main-thread ArrayMesh creation.</summary>
public sealed class ParsedMeshSurface
{
	public Vector3[] Vertices;
	public int[] Indices;
	public Vector3[] Normals;
	public Vector2[] Uvs;
	public Color[] Colours;

	public bool IsValid =>
		Vertices != null && Vertices.Length > 0
		&& Indices != null && Indices.Length >= 3;

	public static bool TryParse(CS2.Component.LOD.Submesh submesh, out ParsedMeshSurface surface)
	{
		surface = null;
		if (submesh?.Data == null || submesh.Data.Length == 0)
			return false;

		cMesh cathodeMesh = ModelUtility.ToMesh(submesh);
		if (cathodeMesh.Vertices.Count == 0 || cathodeMesh.Indices.Count < 3)
			return false;

		Vector3[] vertices = new Vector3[cathodeMesh.Vertices.Count];
		for (int i = 0; i < cathodeMesh.Vertices.Count; i++)
			vertices[i] = cathodeMesh.Vertices[i];

		int[] indices = new int[cathodeMesh.Indices.Count];
		for (int i = 0; i < cathodeMesh.Indices.Count; i++)
			indices[i] = cathodeMesh.Indices[i];

		Vector3[] normals = null;
		if (cathodeMesh.Normals.Count == cathodeMesh.Vertices.Count)
		{
			normals = new Vector3[cathodeMesh.Normals.Count];
			for (int i = 0; i < cathodeMesh.Normals.Count; i++)
				normals[i] = cathodeMesh.Normals[i];
		}

		CathodeCoordinates.ConvertMeshVerticesToGodotHandedness(vertices, normals);

		Vector2[] uvs = null;
		if (cathodeMesh.UVs != null
			&& cathodeMesh.UVs.Length > 0
			&& cathodeMesh.UVs[0] != null
			&& cathodeMesh.UVs[0].Count == cathodeMesh.Vertices.Count)
		{
			uvs = new Vector2[cathodeMesh.UVs[0].Count];
			for (int i = 0; i < cathodeMesh.UVs[0].Count; i++)
				uvs[i] = cathodeMesh.UVs[0][i];
		}

		//What a VERTEX_COLOUR material tints its diffuse with (see ModelReferenceMaterialOverrides.TintsWithVertexColour)
		Color[] colours = null;
		if (cathodeMesh.Colours.Count == cathodeMesh.Vertices.Count)
			colours = cathodeMesh.Colours.ToArray();

		surface = new ParsedMeshSurface
		{
			Vertices = vertices,
			Indices = indices,
			Normals = normals,
			Uvs = uvs,
			Colours = colours,
		};
		return true;
	}

	internal static readonly StringName FacingKey = new StringName("selection_facing");

	//Godot fronts are clockwise. Sum area vectors here to avoid GPU readback
	//during selection. Closed surfaces cancel out.
	private Vector3 DominantFacing()
	{
		Vector3 sum = Vector3.Zero;
		float area = 0f;
		for (int i = 0; i + 2 < Indices.Length; i += 3)
		{
			int a = Indices[i], b = Indices[i + 1], c = Indices[i + 2];
			if ((uint)a >= Vertices.Length || (uint)b >= Vertices.Length || (uint)c >= Vertices.Length)
				continue;
			Vector3 face = (Vertices[c] - Vertices[a]).Cross(Vertices[b] - Vertices[a]);
			sum += face;
			area += face.Length();
		}
		return sum.Length() > area * 0.65f ? sum : Vector3.Zero;
	}

	public ArrayMesh ToArrayMesh()
	{
		ArrayMesh mesh = new ArrayMesh();
		if (!IsValid)
			return mesh;

		using Godot.Collections.Array arrays = new Godot.Collections.Array(); //alive across the native call - see CollisionMeshOverlay.BuildMesh
		arrays.Resize((int)Mesh.ArrayType.Max);
		arrays[(int)Mesh.ArrayType.Vertex] = Vertices;
		arrays[(int)Mesh.ArrayType.Index] = Indices;

		if (Normals != null)
			arrays[(int)Mesh.ArrayType.Normal] = Normals;

		if (Uvs != null)
			arrays[(int)Mesh.ArrayType.TexUV] = Uvs;

		if (Colours != null)
			arrays[(int)Mesh.ArrayType.Color] = Colours;

		LevelViewerMeshUtil.AddSurface(mesh, Mesh.PrimitiveType.Triangles, arrays);
		Vector3 facing = DominantFacing();
		if (facing != Vector3.Zero)
			mesh.SetMeta(FacingKey, facing);
		return mesh;
	}
}
