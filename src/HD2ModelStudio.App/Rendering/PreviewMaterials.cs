using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;

namespace HD2ModelStudio.App.Rendering;

/// <summary>
/// 移植自原项目 IasPreviewMaterials 的核心 3D 贴图材质管线：
/// 支持 BGRA 漫反射贴图、双面渲染、灰模回退、选中高亮以及半透明/镂空网格按视角深度排序。
/// </summary>
public static class PreviewMaterials
{
	public static Material ClayMaterial { get; } = CreateFrozenSolid(Color.FromRgb(186, 194, 206));
	public static Material HighlightMaterial { get; } = CreateFrozenSolid(Color.FromRgb(242, 201, 76));

	public sealed record TextureCache(Dictionary<int, Material> Materials, HashSet<int> MaskedMaterials);

	public static TextureCache BuildTextureCache(IReadOnlyDictionary<int, IasPreviewTexture> textures)
	{
		var materials = new Dictionary<int, Material>();
		var masked = new HashSet<int>();

		foreach (var (matIdx, tex) in textures)
		{
			if (tex.Width <= 0 || tex.Height <= 0 || tex.Bgra.Length < tex.Width * tex.Height * 4)
				continue;

			var bitmap = BitmapSource.Create(
				tex.Width,
				tex.Height,
				96,
				96,
				PixelFormats.Bgra32,
				null,
				tex.Bgra,
				tex.Width * 4);
			bitmap.Freeze();

			var brush = new ImageBrush(bitmap)
			{
				ViewportUnits = BrushMappingMode.Absolute,
				Viewport = new Rect(0, 0, 1, 1),
				TileMode = TileMode.Tile,
				Stretch = Stretch.Fill,
			};
			brush.Freeze();

			var material = new DiffuseMaterial(brush);
			material.Freeze();
			materials[matIdx] = material;

			if (!tex.Flat)
				masked.Add(matIdx);
		}

		return new TextureCache(materials, masked);
	}

	public static void SortMaskedSurfaces(Model3DGroup group, IReadOnlyList<GeometryModel3D> maskedSurfaces, Vector3D lookDirection)
	{
		if (maskedSurfaces.Count < 2)
			return;

		double ComputeDepth(GeometryModel3D surface)
		{
			if (surface.Geometry is not MeshGeometry3D geometry || geometry.TriangleIndices.Count == 0)
				return 0;

			var positions = geometry.Positions;
			var indices = geometry.TriangleIndices;
			double sum = 0;
			foreach (var idx in indices)
				sum += Vector3D.DotProduct(lookDirection, (Vector3D)positions[idx]);
			return sum / indices.Count;
		}

		var opaqueCount = group.Children.Count - maskedSurfaces.Count;
		if (opaqueCount < 0)
			return;

		var ordered = maskedSurfaces.OrderByDescending(ComputeDepth).ToArray();
		if (!group.Children.Skip(opaqueCount).SequenceEqual(ordered))
			group.Children = new Model3DCollection(group.Children.Take(opaqueCount).Concat(ordered));
	}

	private static Material CreateFrozenSolid(Color color)
	{
		var brush = new SolidColorBrush(color);
		brush.Freeze();
		var mat = new DiffuseMaterial(brush);
		mat.Freeze();
		return mat;
	}
}
