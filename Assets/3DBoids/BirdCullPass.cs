using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

// Lists the bird triangles that cover a pixel and draws the far shadow map, once URP knows this frame's shadow matrices
class BirdCullPass : ScriptableRenderPass
{
  class PassData
  {
    public ComputeShader shader;
    public ComputeBuffer shadowDepth;
    public int clearKernel, cullKernel, argsKernel, groupsX, groupsY;
    public Matrix4x4 worldToPixel, worldToShadow;
    public Vector4 nearSphere;
    public Vector2 viewSize, depthBias;
    public Vector3 lightDirection;
    public float nearPlane, normalBias, farBias;
    public int tileSize;
    public RectInt rect;
  }

  readonly ComputeShader shader;
  readonly int clearKernel, cullKernel, argsKernel, groupsX, groupsY;
  readonly Bounds flock;
  readonly float birdScale;
  readonly bool drawShadows;
  ComputeBuffer shadowDepth;

  public BirdCullPass(ComputeShader shader, int groupsX, int groupsY, Bounds flock, float birdScale, bool drawShadows)
  {
    this.shader = shader;
    this.groupsX = groupsX;
    this.groupsY = groupsY;
    this.flock = flock;
    this.birdScale = birdScale;
    this.drawShadows = drawShadows;
    clearKernel = shader.FindKernel("ClearShadow");
    cullKernel = shader.FindKernel("CullBirds");
    argsKernel = shader.FindKernel("BuildBirdArgs");
    renderPassEvent = RenderPassEvent.BeforeRenderingShadows;
  }

  public void Release()
  {
    shadowDepth?.Release();
    shadowDepth = null;
  }

  public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
  {
    var camera = frameData.Get<UniversalCameraData>();
    var rendering = frameData.Get<UniversalRenderingData>();
    var lights = frameData.Get<UniversalLightData>();
    var shadows = frameData.Get<UniversalShadowData>();
    using var builder = renderGraph.AddUnsafePass<PassData>("Cull Birds", out var data);
    data.shader = shader;
    data.clearKernel = clearKernel;
    data.cullKernel = cullKernel;
    data.argsKernel = argsKernel;
    data.groupsX = groupsX;
    data.groupsY = groupsY;

    var target = camera.cameraTargetDescriptor;
    var half = new Vector3(target.width * 0.5f, target.height * 0.5f, 1);
    data.worldToPixel = Matrix4x4.Translate(new Vector3(half.x, half.y, 0)) * Matrix4x4.Scale(half) * camera.GetProjectionMatrix() * camera.GetViewMatrix();
    data.viewSize = new Vector2(target.width, target.height);
    data.nearPlane = camera.camera.orthographic ? 0 : camera.camera.nearClipPlane;

    data.rect = default;
    data.farBias = 0;
    int width = shadows.mainLightShadowmapWidth, height = shadows.mainLightShadowmapHeight;
    int cascades = shadows.mainLightShadowCascadesCount;
    data.tileSize = 1;
    if (drawShadows && shadows.supportsMainLightShadows && lights.mainLightIndex >= 0)
    {
      var light = lights.visibleLights[lights.mainLightIndex];
      int size = ShadowUtils.GetMaxTileResolutionInAtlas(width, height, cascades);
      if (Slice(0, out var near) && Slice(cascades - 1, out var far))
      {
        var bias = ShadowUtils.GetShadowBias(ref light, lights.mainLightIndex, shadows, far.projectionMatrix, size);
        data.lightDirection = -light.localToWorldMatrix.GetColumn(2);
        data.normalBias = bias.y;
        data.farBias = bias.x;
        data.depthBias = new Vector2(1 / 65535f, ShadowUtils.GetSlopeScaleDepthBias(ref light, shadows, lights.mainLightIndex));
        data.tileSize = size;

        // World space to texels of the atlas, as the receivers look them up
        var toAtlas = Matrix4x4.Scale(new Vector3(width, height, 1)) * far.shadowTransform * Matrix4x4.Translate(data.lightDirection * bias.x);
        Vector2 min = Vector2.positiveInfinity, max = Vector2.negativeInfinity;
        for (int i = 0; i < 8; i++)
        {
          var corner = toAtlas.MultiplyPoint3x4(flock.center + Vector3.Scale(flock.extents, new Vector3(i % 2 * 2 - 1, i / 2 % 2 * 2 - 1, i / 4 * 2 - 1)));
          min = Vector2.Min(min, corner);
          max = Vector2.Max(max, corner);
        }
        var tile = new Vector2(far.offsetX, far.offsetY);
        min = Vector2.Max(tile, Vector2.Min(min, tile + Vector2.one * (size - 1)));
        max = Vector2.Max(min + Vector2.one, Vector2.Min(max, tile + Vector2.one * size));
        data.rect.SetMinMax(Vector2Int.FloorToInt(min), Vector2Int.CeilToInt(max));
        data.worldToShadow = Matrix4x4.Translate(new Vector3(-data.rect.x, -data.rect.y, 0)) * toAtlas;

        // URP looks up the near map inside this sphere, birds up to a bird length around it still cast into it
        data.nearSphere = near.splitData.cullingSphere;
        data.nearSphere.w = Mathf.Pow(data.nearSphere.w + birdScale, 2);
      }

      bool Slice(int cascade, out ShadowSliceData slice)
      {
        return ShadowUtils.ExtractDirectionalLightMatrix(ref rendering.cullResults, shadows, lights.mainLightIndex, cascade,
          width, height, size, light.light.shadowNearPlane, out _, out slice);
      }
    }

    // Grows in steps of 8M texels, the area changes as the camera moves
    int texels = drawShadows ? (data.rect.width * data.rect.height | 0x7fffff) + 1 : 1;
    if (shadowDepth == null || shadowDepth.count < texels)
    {
      Release();
      shadowDepth = new ComputeBuffer(texels, 4);
    }
    data.shadowDepth = shadowDepth;

    builder.AllowPassCulling(false);
    builder.AllowGlobalStateModification(true);
    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
    {
      var cmd = context.cmd;
      cmd.SetComputeMatrixParam(data.shader, "worldToPixel", data.worldToPixel);
      cmd.SetComputeVectorParam(data.shader, "viewSize", data.viewSize);
      cmd.SetComputeFloatParam(data.shader, "nearPlane", data.nearPlane);
      cmd.SetComputeVectorParam(data.shader, "nearSphere", data.nearSphere);
      cmd.SetComputeMatrixParam(data.shader, "worldToShadow", data.worldToShadow);
      cmd.SetComputeVectorParam(data.shader, "lightDirection", data.lightDirection);
      cmd.SetComputeFloatParam(data.shader, "normalBias", data.normalBias);
      cmd.SetComputeVectorParam(data.shader, "depthBias", data.depthBias);
      cmd.SetComputeVectorParam(data.shader, "shadowSize", (Vector2)data.rect.size);
      if (data.rect.height > 0)
      {
        cmd.SetComputeBufferParam(data.shader, data.clearKernel, "shadowDepth", data.shadowDepth);
        cmd.DispatchCompute(data.shader, data.clearKernel, Mathf.CeilToInt(data.rect.width / 256f), data.rect.height, 1);
      }
      cmd.SetComputeBufferParam(data.shader, data.cullKernel, "shadowDepth", data.shadowDepth);
      cmd.DispatchCompute(data.shader, data.cullKernel, data.groupsX, data.groupsY, 1);
      cmd.DispatchCompute(data.shader, data.argsKernel, 1, 1, 1);

      cmd.SetGlobalBuffer("shadowDepth", data.shadowDepth);
      cmd.SetGlobalVector("shadowRect", new Vector4(data.rect.x, data.rect.y, data.rect.width, data.rect.height));
      cmd.SetGlobalFloat("shadowTile", data.tileSize);
      cmd.SetGlobalFloat("farBias", data.farBias);
    });
  }
}
