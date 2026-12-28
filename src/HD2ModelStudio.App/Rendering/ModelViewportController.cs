using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2ModelStudio.Core;
using HD2SourceModel;

namespace HD2ModelStudio.App.Rendering;

/// <summary>
/// 交互式 WPF 3D 模型浏览器控制器（v0.2.1）：
/// - 完整漫反射贴图、半透明深度排序与双面渲染
/// - 实时 HD2 骨骼动作与整体/头部倍率预览
/// - 原版潜兵对照渲染（并排对比 / 半透明叠加对比，继承自原版 IasModelFitDialog）
/// </summary>
public sealed class ModelViewportController
{
	private static readonly Material ReferenceSideBySideMaterial = CreateFrozenSolid(Color.FromRgb(220, 185, 130));
	private static readonly Material ReferenceOverlayMaterial = CreateFrozenSolid(Color.FromArgb(110, 255, 213, 151));

	private readonly Viewport3D viewport;
	private readonly Model3DGroup lightGroup = new();
	private readonly Model3DGroup sceneGroup = new();
	private readonly Model3DGroup referenceGroup = new();
	private readonly PerspectiveCamera camera = new() { FieldOfView = 40, NearPlaneDistance = 0.05, FarPlaneDistance = 5000 };
	private readonly List<(PreviewMeshPart Part, MeshGeometry3D Geometry, GeometryModel3D Surface, bool IsMasked)> renderedParts = [];
	private readonly List<GeometryModel3D> maskedSurfaces = [];

	private PreviewModelData? currentModel;
	private PreviewModelData? referenceModel;
	private PreviewMaterials.TextureCache? currentTextures;
	private Vec3[][]? currentPosedPoints;
	private HashSet<int> hiddenParts = [];
	private int? highlightedPartIndex;
	private bool useTextures = true;
	private bool showReference;
	private bool overlayReference;

	private Point3D target = new(0, 0, 0.9);
	private double distance = 2.8;
	private double yawRadians = -Math.PI * 0.5;
	private double pitchRadians = 0.12;
	private double modelRadius = 1.0;

	private bool isRotating;
	private bool isPanning;
	private Point lastMousePosition;

	public ModelViewportController(Viewport3D viewport)
	{
		this.viewport = viewport;
		viewport.Camera = camera;

		var root = new Model3DGroup();
		root.Children.Add(lightGroup);
		root.Children.Add(sceneGroup);
		root.Children.Add(referenceGroup);

		viewport.Children.Clear();
		viewport.Children.Add(new ModelVisual3D { Content = root });

		viewport.MouseLeftButtonDown += OnMouseLeftButtonDown;
		viewport.MouseLeftButtonUp += OnMouseButtonUp;
		viewport.MouseRightButtonDown += OnMouseRightButtonDown;
		viewport.MouseRightButtonUp += OnMouseButtonUp;
		viewport.MouseDown += OnMouseDown;
		viewport.MouseUp += OnMouseButtonUp;
		viewport.MouseMove += OnMouseMove;
		viewport.MouseWheel += OnMouseWheel;

		UpdateLighting();
		UpdateCamera();
	}

	public bool UseTextures
	{
		get => useTextures;
		set
		{
			if (useTextures == value) return;
			useTextures = value;
			UpdateLighting();
			RefreshMaterials();
		}
	}

	public void LoadModel(PreviewModelData model)
	{
		currentModel = model;
		currentTextures = PreviewMaterials.BuildTextureCache(model.TexturesByMaterialIndex);
		currentPosedPoints = null;
		hiddenParts = model.Parts.Where(p => !p.DefaultVisible).Select(p => p.PartIndex).ToHashSet();
		highlightedPartIndex = null;

		UpdateLighting();
		RebuildScene();
		RebuildReferenceScene();
		ResetCameraToFit();
	}

	public void SetReferenceModel(PreviewModelData? reference, bool visible, bool overlay)
	{
		referenceModel = reference;
		showReference = visible && reference is not null;
		overlayReference = overlay;
		RebuildReferenceScene();
	}

	/// <summary>原地更新所有可见网格的顶点坐标，用于 30fps 实时动作播放与缩放预览（不重建材质和场景树）。</summary>
	public void ApplyPosedPoints(Vec3[][]? posedPoints)
	{
		currentPosedPoints = posedPoints;
		if (currentModel is null) return;

		foreach (var (part, geometry, _, _) in renderedParts)
		{
			var src = posedPoints is not null && part.PartIndex < posedPoints.Length
				? posedPoints[part.PartIndex]
				: part.Points;

			var positions = new Point3DCollection(src.Length);
			foreach (var p in src)
				positions.Add(new Point3D(p.X, p.Y, p.Z));
			positions.Freeze();
			geometry.Positions = positions;
		}
	}

	public void Clear()
	{
		currentModel = null;
		currentTextures = null;
		currentPosedPoints = null;
		renderedParts.Clear();
		maskedSurfaces.Clear();
		sceneGroup.Children.Clear();
		referenceGroup.Children.Clear();
	}

	public void SetPartVisibility(int partIndex, bool visible)
	{
		if (visible) hiddenParts.Remove(partIndex);
		else hiddenParts.Add(partIndex);
		RebuildScene();
	}

	public void SetAllPartsVisibility(bool visible)
	{
		if (currentModel is null) return;
		hiddenParts = visible ? [] : currentModel.Parts.Select(p => p.PartIndex).ToHashSet();
		RebuildScene();
	}

	public void SetHighlightedPart(int? partIndex)
	{
		highlightedPartIndex = partIndex;
		RefreshMaterials();
	}

	public void ResetCameraToFit()
	{
		if (currentModel is null)
		{
			target = new(0, 0, 0.9);
			distance = 2.8;
			yawRadians = -Math.PI * 0.5;
			pitchRadians = 0.12;
			UpdateCamera();
			return;
		}

		var min = currentModel.BoundsMin;
		var max = currentModel.BoundsMax;
		var cx = (min.X + max.X) * 0.5;
		var cy = (min.Y + max.Y) * 0.5;
		var cz = (min.Z + max.Z) * 0.5;
		var dx = max.X - min.X;
		var dy = max.Y - min.Y;
		var dz = max.Z - min.Z;
		modelRadius = Math.Max(0.25, Math.Sqrt(dx * dx + dy * dy + dz * dz) * 0.5);

		target = new Point3D(cx, cy, cz);
		distance = modelRadius * 2.6;
		yawRadians = -Math.PI * 0.5;
		pitchRadians = 0.10;
		camera.NearPlaneDistance = Math.Max(0.01, modelRadius * 0.01);
		camera.FarPlaneDistance = Math.Max(200, modelRadius * 100);
		UpdateCamera();
	}

	private void UpdateLighting()
	{
		lightGroup.Children.Clear();
		var hasTextures = useTextures && currentTextures is { Materials.Count: > 0 };
		if (hasTextures)
		{
			// 贴图模式以高亮度环境光还原原版色彩，同时保留轻量方向光避免灰模对照件或未贴图部件发平发暗
			lightGroup.Children.Add(new AmbientLight(Color.FromRgb(225, 225, 225)));
			lightGroup.Children.Add(new DirectionalLight(Color.FromRgb(42, 42, 42), new Vector3D(0.45, -0.7, -0.8)));
		}
		else
		{
			lightGroup.Children.Add(new AmbientLight(Color.FromRgb(110, 115, 125)));
			lightGroup.Children.Add(new DirectionalLight(Colors.White, new Vector3D(0.45, -0.7, -0.8)));
			lightGroup.Children.Add(new DirectionalLight(Color.FromRgb(125, 135, 155), new Vector3D(-0.6, 0.5, 0.4)));
		}
	}

	private void RebuildScene()
	{
		renderedParts.Clear();
		maskedSurfaces.Clear();
		if (currentModel is null)
		{
			sceneGroup.Children.Clear();
			return;
		}

		var opaque = new List<GeometryModel3D>();
		var masked = new List<GeometryModel3D>();

		foreach (var part in currentModel.Parts)
		{
			if (hiddenParts.Contains(part.PartIndex) || part.Indices.Length == 0)
				continue;

			var srcPoints = currentPosedPoints is not null && part.PartIndex < currentPosedPoints.Length
				? currentPosedPoints[part.PartIndex]
				: part.Points;

			var positions = new Point3DCollection(srcPoints.Length);
			foreach (var p in srcPoints)
				positions.Add(new Point3D(p.X, p.Y, p.Z));
			positions.Freeze();

			var triangles = new Int32Collection(part.Indices);
			triangles.Freeze();

			var uvs = new PointCollection(part.Uvs.Length);
			foreach (var (u, v) in part.Uvs)
				uvs.Add(new Point(u, v));
			uvs.Freeze();

			var geometry = new MeshGeometry3D
			{
				Positions = positions,
				TriangleIndices = triangles,
				TextureCoordinates = uvs,
			};

			var material = ResolveMaterial(part, out var isMasked);
			var surface = new GeometryModel3D(geometry, material) { BackMaterial = material };
			renderedParts.Add((part, geometry, surface, isMasked));

			if (isMasked)
			{
				masked.Add(surface);
				maskedSurfaces.Add(surface);
			}
			else
			{
				opaque.Add(surface);
			}
		}

		var children = new Model3DCollection(opaque.Count + masked.Count);
		foreach (var s in opaque) children.Add(s);
		foreach (var s in masked) children.Add(s);
		sceneGroup.Children = children;

		PreviewMaterials.SortMaskedSurfaces(sceneGroup, maskedSurfaces, camera.LookDirection);
	}

	private void RebuildReferenceScene()
	{
		referenceGroup.Children.Clear();
		if (!showReference || referenceModel is null)
			return;

		// 将原版潜兵脚底与当前模型脚底对齐；并排模式横向偏移，叠加模式同心重叠
		var curMin = currentModel?.BoundsMin ?? Vec3.Zero;
		var curMax = currentModel?.BoundsMax ?? new Vec3(0, 0, 1.8);
		var refMin = referenceModel.BoundsMin;
		var refMax = referenceModel.BoundsMax;

		var curCx = (curMin.X + curMax.X) * 0.5;
		var curCy = (curMin.Y + curMax.Y) * 0.5;
		var refCx = (refMin.X + refMax.X) * 0.5;
		var refCy = (refMin.Y + refMax.Y) * 0.5;

		var sideOffsetX = overlayReference ? 0.0 : Math.Max(1.05, ((curMax.X - curMin.X) + (refMax.X - refMin.X)) * 0.65);
		var dx = (curCx - refCx) + sideOffsetX;
		var dy = curCy - refCy;
		var dz = curMin.Z - refMin.Z;

		var mat = overlayReference ? ReferenceOverlayMaterial : ReferenceSideBySideMaterial;
		var children = new Model3DCollection();
		foreach (var part in referenceModel.Parts)
		{
			if (part.Indices.Length == 0) continue;
			var positions = new Point3DCollection(part.Points.Length);
			foreach (var p in part.Points)
				positions.Add(new Point3D(p.X + dx, p.Y + dy, p.Z + dz));
			positions.Freeze();

			var triangles = new Int32Collection(part.Indices);
			triangles.Freeze();

			var geom = new MeshGeometry3D { Positions = positions, TriangleIndices = triangles };
			children.Add(new GeometryModel3D(geom, mat) { BackMaterial = mat });
		}
		referenceGroup.Children = children;
	}

	private void RefreshMaterials()
	{
		foreach (var (part, _, surface, _) in renderedParts)
		{
			var material = ResolveMaterial(part, out _);
			surface.Material = material;
			surface.BackMaterial = material;
		}
	}

	private Material ResolveMaterial(PreviewMeshPart part, out bool isMasked)
	{
		isMasked = false;
		if (highlightedPartIndex == part.PartIndex)
			return PreviewMaterials.HighlightMaterial;

		if (useTextures && currentTextures is not null && currentTextures.Materials.TryGetValue(part.MaterialIndex, out var texMat))
		{
			isMasked = currentTextures.MaskedMaterials.Contains(part.MaterialIndex);
			return texMat;
		}

		return PreviewMaterials.ClayMaterial;
	}

	private void UpdateCamera()
	{
		var cosPitch = Math.Cos(pitchRadians);
		var offset = new Vector3D(
			distance * cosPitch * Math.Cos(yawRadians),
			distance * cosPitch * Math.Sin(yawRadians),
			distance * Math.Sin(pitchRadians));

		camera.Position = target + offset;
		var look = target - camera.Position;
		look.Normalize();
		camera.LookDirection = look;
		camera.UpDirection = new Vector3D(0, 0, 1);

		if (maskedSurfaces.Count >= 2)
			PreviewMaterials.SortMaskedSurfaces(sceneGroup, maskedSurfaces, look);
	}

	private static Material CreateFrozenSolid(Color color)
	{
		var brush = new SolidColorBrush(color);
		brush.Freeze();
		var mat = new DiffuseMaterial(brush);
		mat.Freeze();
		return mat;
	}

	private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		isRotating = true;
		lastMousePosition = e.GetPosition(viewport);
		viewport.CaptureMouse();
	}

	private void OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
	{
		isPanning = true;
		lastMousePosition = e.GetPosition(viewport);
		viewport.CaptureMouse();
	}

	private void OnMouseDown(object sender, MouseButtonEventArgs e)
	{
		if (e.ChangedButton == MouseButton.Middle)
		{
			isPanning = true;
			lastMousePosition = e.GetPosition(viewport);
			viewport.CaptureMouse();
		}
	}

	private void OnMouseButtonUp(object sender, MouseButtonEventArgs e)
	{
		isRotating = false;
		isPanning = false;
		if (viewport.IsMouseCaptured)
			viewport.ReleaseMouseCapture();
	}

	private void OnMouseMove(object sender, MouseEventArgs e)
	{
		if (!isRotating && !isPanning) return;
		var current = e.GetPosition(viewport);
		var dx = current.X - lastMousePosition.X;
		var dy = current.Y - lastMousePosition.Y;
		lastMousePosition = current;

		if (isRotating)
		{
			yawRadians -= dx * 0.01;
			pitchRadians = Math.Clamp(pitchRadians + dy * 0.01, -Math.PI * 0.48, Math.PI * 0.48);
			UpdateCamera();
		}
		else if (isPanning)
		{
			var right = Vector3D.CrossProduct(camera.LookDirection, camera.UpDirection);
			if (right.LengthSquared > 1e-8) right.Normalize();
			var up = Vector3D.CrossProduct(right, camera.LookDirection);
			if (up.LengthSquared > 1e-8) up.Normalize();

			var panScale = distance * 0.0018;
			target -= right * (dx * panScale);
			target += up * (dy * panScale);
			UpdateCamera();
		}
	}

	private void OnMouseWheel(object sender, MouseWheelEventArgs e)
	{
		var factor = e.Delta > 0 ? 0.88 : 1.14;
		distance = Math.Clamp(distance * factor, modelRadius * 0.25, modelRadius * 20.0);
		UpdateCamera();
	}
}
