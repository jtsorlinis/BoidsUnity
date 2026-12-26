using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Unity.Mathematics;
using Unity.Collections;

struct Boid3D
{
  public float3 pos;
  public float3 vel;
}

public class Main3D : MonoBehaviour
{
  // Grid cells per prefix sum group, the shader's blockCells
  const int blockCells = 1024;
  const int boidBlockSize = 256;
  const int searchBlockSize = 64;
  // A bird is a body and two wings, see BirdShape.hlsl
  const int trianglesPerBird = 3;
  const int birdsPerBatch = 256;
  const int trianglesPerDraw = 1 << 20;
  const int shadowSlices = 16;

  [Header("Performance")]
  bool useGpu = false;
  [SerializeField] int numBoids = 32;
  int pendingNumBoids;

  [Header("Settings")]
  [SerializeField] float maxSpeed = 2f;
  [SerializeField] float edgeMargin = 0.5f;
  [SerializeField] float visualRange = .5f;
  float visualRangeSq => visualRange * visualRange;
  [SerializeField] float minDistance = 0.18f;
  float minDistanceSq => minDistance * minDistance;
  float invMinDistanceSq => 1 / minDistanceSq;
  [SerializeField] float cohesionFactor = 2;
  [SerializeField] float separationFactor = 1;
  [SerializeField] float alignmentFactor = 5;

  [Header("Prefabs")]
  [SerializeField] BoidsUI ui;
  [SerializeField] ComputeShader boidComputeShader;
  [SerializeField] ComputeShader gridShader;
  [SerializeField] Material boidMaterial;
  // Draws the boids as birds rather than triangles
  Material birdMaterial;
  // On to begin with, like the UI's switch
  bool birds = true;
  RenderParams rp;
  Mesh triangleMesh;
  GraphicsBuffer meshPositions, meshNormals;
  Material shadowMaterial;
  GraphicsBuffer shadowIndices, shadowArgs;
  Bounds[] shadowBounds;
  int buildShadowArgsKernel;
  Mesh triangleBatch;
  GraphicsBuffer birdArgs;
  ComputeBuffer triangleCount;
  int cullBirdsKernel, buildBirdArgsKernel;
  [SerializeField] Transform floorPlane;

  float spaceBounds;
  float xBound, yBound, zBound;
  float minSpeed;

  float turnSpeed;
  NativeArray<Boid3D> boids;
  NativeArray<Boid3D> boidsTemp;

  int updateBoidsKernel, generateBoidsKernel;
  int updateGridKernel, clearGridKernel, sumBlocksKernel, scanSumsKernel, prefixSumKernel, sortBoidsKernel;
  int boidGroupsX, boidGroupsY;
  int blockGroupsX, blockGroupsY;
  int updateGroupsX, updateGroupsY;

  ComputeBuffer boidBuffer;
  ComputeBuffer boidBufferOut;
  ComputeBuffer cellBuffer;
  ComputeBuffer cellBufferOut;
  ComputeBuffer gridOffsetBuffer;
  ComputeBuffer nextOffsetBuffer;
  ComputeBuffer gridOffsetBufferIn;
  ComputeBuffer gridSumsBuffer;

  // Index is particle ID, x value is position flattened to 1D array, y value is grid cell offset
  int2[] grid;
  int[] gridOffsets;
  int gridDimY, gridDimX, gridDimZ, gridTotalCells, blocks;
  float gridCellSize;
  float3 gridEdge;
  bool gridDirty;
  float nextDeltaTime;

  const int cpuLimit = 1 << 16;
  // Highest count the slider offers (about 16M)
  const int gpuLimit = 16776960;

  void Awake()
  {
    ui.SetLimits(cpuLimit, gpuLimit);
    ui.SetGpu(useGpu);
    ui.NumBoidsChanged += SetNumBoids;
    ui.GpuChanged += SetGpu;
    ui.BirdsChanged += SetBirds;
    triangleMesh = Meshes.MakeTriangle();
  }

  // Start is called before the first frame update
  void Start()
  {
    ui.SetNumBoids(numBoids);
    spaceBounds = Mathf.Max(1, Mathf.Pow(numBoids, 1f / 3f) / 7.5f + edgeMargin);
    GetComponent<MoveCamera3D>().ResetView(new Vector3(0, 0, -spaceBounds * 3.8f));
    // URP fits its shadow cascades around the camera out to the shadow distance: far enough to cover the flock from the start
    var pipeline = (UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline;
    pipeline.shadowDistance = spaceBounds * 6.5f;
    pipeline.mainLightShadowmapResolution = 16384;
    floorPlane.localScale = new Vector3(spaceBounds / 2.5f, 1, spaceBounds / 2.5f);
    floorPlane.position = new Vector3(0, -spaceBounds - 1f, 0);
    xBound = 2 * spaceBounds - edgeMargin;
    yBound = spaceBounds - edgeMargin;
    zBound = 2 * spaceBounds - edgeMargin;
    turnSpeed = maxSpeed * 3;
    minSpeed = maxSpeed * 0.75f;

    // Get kernel IDs
    updateBoidsKernel = boidComputeShader.FindKernel("UpdateBoids");
    generateBoidsKernel = boidComputeShader.FindKernel("GenerateBoids");
    updateGridKernel = gridShader.FindKernel("UpdateGrid");
    clearGridKernel = gridShader.FindKernel("ClearGrid");
    sumBlocksKernel = gridShader.FindKernel("SumBlocks");
    scanSumsKernel = gridShader.FindKernel("ScanSums");
    prefixSumKernel = gridShader.FindKernel("PrefixSum");
    sortBoidsKernel = gridShader.FindKernel("SortBoids");
    cullBirdsKernel = gridShader.FindKernel("CullBirds");

    (boidGroupsX, boidGroupsY) = DispatchGroups(numBoids, boidBlockSize);
    boidComputeShader.SetInt("boidStride", boidGroupsX * boidBlockSize);
    gridShader.SetInt("boidStride", boidGroupsX * boidBlockSize);
    (updateGroupsX, updateGroupsY) = DispatchGroups(numBoids, searchBlockSize);
    boidComputeShader.SetInt("updateGroupsX", updateGroupsX);

    // Setup compute buffer
    boidBuffer = new ComputeBuffer(numBoids, 24);
    boidBufferOut = new ComputeBuffer(numBoids, 24);
    boidComputeShader.SetInt("numBoids", numBoids);
    boidComputeShader.SetFloat("maxSpeed", maxSpeed);
    boidComputeShader.SetFloat("minSpeed", minSpeed);
    boidComputeShader.SetFloat("visualRangeSq", visualRangeSq);
    boidComputeShader.SetFloat("minDistanceSq", minDistanceSq);
    boidComputeShader.SetFloat("invMinDistanceSq", invMinDistanceSq);
    boidComputeShader.SetFloat("turnSpeed", turnSpeed);
    boidComputeShader.SetFloat("xBound", xBound);
    boidComputeShader.SetFloat("yBound", yBound);
    boidComputeShader.SetFloat("zBound", zBound);
    boidComputeShader.SetFloat("cohesionFactor", cohesionFactor);
    boidComputeShader.SetFloat("separationFactor", separationFactor);
    boidComputeShader.SetFloat("alignmentFactor", alignmentFactor);

    // Spatial grid setup
    gridCellSize = visualRange;
    // Cells are half as wide in x
    gridDimX = (Mathf.FloorToInt(xBound * 2 / gridCellSize) + 20) * 2;
    gridDimY = Mathf.FloorToInt(yBound * 2 / gridCellSize) + 20;
    gridDimZ = Mathf.FloorToInt(zBound * 2 / gridCellSize) + 20;
    gridTotalCells = gridDimX * gridDimY * gridDimZ;
    // Boids can't move further out, so that the search never leaves the grid
    gridEdge = new float3(gridDimX / 4 - 2, gridDimY / 2 - 2, gridDimZ / 2 - 2) * gridCellSize;

    // Generate boids (and the grid) on GPU if over CPU limit
    if (numBoids <= cpuLimit)
    {
      // Populate on CPU and send to GPU
      boids = new NativeArray<Boid3D>(numBoids, Allocator.Persistent);
      boidsTemp = new NativeArray<Boid3D>(numBoids, Allocator.Persistent);
      grid = new int2[numBoids];
      gridOffsets = new int[gridTotalCells];
      for (int i = 0; i < numBoids; i++)
      {
        var boid = new Boid3D();
        boid.pos = new float3(UnityEngine.Random.Range(-xBound, xBound), UnityEngine.Random.Range(-yBound, yBound), UnityEngine.Random.Range(-zBound, zBound));
        boid.vel = new float3(UnityEngine.Random.Range(-maxSpeed, maxSpeed), UnityEngine.Random.Range(-maxSpeed, maxSpeed), UnityEngine.Random.Range(-maxSpeed, maxSpeed));
        boids[i] = boid;
      }
      boidBuffer.SetData(boids);
    }
    // Populate on GPU
    else
    {
      boidComputeShader.SetBuffer(generateBoidsKernel, "boidsOut", boidBuffer);
      boidComputeShader.SetInt("randSeed", UnityEngine.Random.Range(0, int.MaxValue));
      boidComputeShader.Dispatch(generateBoidsKernel, boidGroupsX, boidGroupsY, 1);
    }

    // Set shader renderParams
    rp = new RenderParams(boidMaterial);
    rp.matProps = new MaterialPropertyBlock();
    rp.shadowCastingMode = ShadowCastingMode.On;
    rp.receiveShadows = true;
    rp.worldBounds = new Bounds(Vector3.zero, 2 * new Vector3(xBound + 1, yBound + 1, zBound + 1));
    birdMaterial = new Material(boidMaterial);
    birdMaterial.EnableKeyword("_BIRDS");

    int vertCount = triangleMesh.vertexCount;
    meshPositions = new GraphicsBuffer(GraphicsBuffer.Target.Structured, vertCount, 3 * sizeof(float));
    meshPositions.SetData(triangleMesh.vertices);
    meshNormals = new GraphicsBuffer(GraphicsBuffer.Target.Structured, vertCount, 3 * sizeof(float));
    meshNormals.SetData(triangleMesh.normals);
    rp.matProps.SetBuffer("meshPositions", meshPositions);
    rp.matProps.SetBuffer("meshNormals", meshNormals);
    rp.matProps.SetInteger("vertCount", vertCount);

    cellBuffer = new ComputeBuffer(numBoids, 4);
    cellBufferOut = new ComputeBuffer(numBoids, 4);
    gridOffsetBuffer = new ComputeBuffer(gridTotalCells, 4);
    nextOffsetBuffer = new ComputeBuffer(gridTotalCells, 4);
    gridOffsetBufferIn = new ComputeBuffer(gridTotalCells, 4);
    (blockGroupsX, blockGroupsY) = DispatchGroups(gridTotalCells, blockCells);
    blocks = blockGroupsX * blockGroupsY;
    gridSumsBuffer = new ComputeBuffer(blocks, 4);
    gridShader.SetInt("numBoids", numBoids);
    gridShader.SetBuffer(updateGridKernel, "gridOffsetBuffer", gridOffsetBufferIn);

    gridShader.SetBuffer(clearGridKernel, "gridOffsetBuffer", gridOffsetBufferIn);

    gridShader.SetBuffer(sumBlocksKernel, "gridOffsetBufferIn", gridOffsetBufferIn);
    gridShader.SetBuffer(sumBlocksKernel, "gridSumsBuffer", gridSumsBuffer);

    gridShader.SetBuffer(scanSumsKernel, "gridSumsBuffer", gridSumsBuffer);

    gridShader.SetBuffer(prefixSumKernel, "gridOffsetBufferIn", gridOffsetBufferIn);
    gridShader.SetBuffer(prefixSumKernel, "gridSumsBufferIn", gridSumsBuffer);

    gridShader.SetBuffer(sortBoidsKernel, "gridOffsetBufferIn", gridOffsetBufferIn);

    gridShader.SetFloat("gridInverseCellSize", 1.0f / gridCellSize);
    gridShader.SetInt("gridDimY", gridDimY);
    gridShader.SetInt("gridDimX", gridDimX);
    gridShader.SetInt("gridDimZ", gridDimZ);
    gridShader.SetVector("gridEdge", (Vector3)gridEdge);
    gridShader.SetInt("gridTotalCells", gridTotalCells);
    gridShader.SetInt("blocks", blocks);
    gridShader.SetInt("blockGroupsX", blockGroupsX);

    boidComputeShader.SetBuffer(updateBoidsKernel, "gridOffsetBufferIn", gridOffsetBufferIn);
    boidComputeShader.SetFloat("gridInverseCellSize", 1.0f / gridCellSize);
    boidComputeShader.SetInt("gridDimY", gridDimY);
    boidComputeShader.SetInt("gridDimX", gridDimX);
    boidComputeShader.SetInt("gridDimZ", gridDimZ);
    boidComputeShader.SetVector("gridEdge", (Vector3)gridEdge);
    // Small flocks and CPU mode keep the single draw for both passes.
    if (numBoids > cpuLimit && SystemInfo.supportsIndirectArgumentsBuffer)
    {
      SetupBirdDraws();
    }
    BindBoidBuffers();
    gridDirty = true;
  }

  // Update is called once per frame
  void Update()
  {
    // Restart here rather than from the UI callback, which can run after this frame's draw calls
    // and free the buffers they use before the frame renders
    if (pendingNumBoids > 0)
    {
      numBoids = Mathf.Min(pendingNumBoids, useGpu ? gpuLimit : cpuLimit);
      pendingNumBoids = 0;
      OnDestroy();
      Start();
    }

    if (useGpu)
    {
      if (gridDirty)
      {
        nextDeltaTime = Time.deltaTime;
        gridShader.SetFloat("deltaTime", nextDeltaTime);

        // Clear indices
        gridShader.Dispatch(clearGridKernel, blockGroupsX, blockGroupsY, 1);

        // Count the boids in each cell and sort them
        gridShader.Dispatch(updateGridKernel, boidGroupsX, boidGroupsY, 1);
        GenerateOffsets();
        gridShader.Dispatch(sortBoidsKernel, boidGroupsX, boidGroupsY, 1);
        SwapBoidBuffers();
        gridDirty = false;
      }

      boidComputeShader.SetFloat("deltaTime", nextDeltaTime);
      nextDeltaTime = Time.deltaTime;
      boidComputeShader.SetFloat("nextDeltaTime", nextDeltaTime);

      GenerateOffsets();

      // Compute boid behaviours
      boidComputeShader.Dispatch(updateBoidsKernel, updateGroupsX, updateGroupsY, 1);
      SwapBoidBuffers();
    }
    else
    {
      // Spatial grid
      ClearGrid();
      UpdateGrid();
      GenerateGridOffsets();
      RearrangeBoids();

      float deltaTime = Time.deltaTime;
      float3 edge = gridEdge;
      for (int i = 0; i < numBoids; i++)
      {
        var boid = boidsTemp[i];
        MergedBehaviours(ref boid, deltaTime);
        LimitSpeed(ref boid);
        KeepInBounds(ref boid, deltaTime);
        boid.pos = math.clamp(boid.pos + boid.vel * deltaTime, -edge, edge);
        boids[i] = boid;
      }
      boidBuffer.SetData(boids);
    }

    var draw = rp;
    draw.material = birds ? birdMaterial : boidMaterial;
    if (birds && useGpu && shadowArgs != null)
    {
      DrawBirdShadows();
      draw.shadowCastingMode = ShadowCastingMode.Off;
      draw.matProps.SetInteger("culled", 1);
      for (int i = 0; i < birdArgs.count; i++)
      {
        draw.matProps.SetInteger("firstTriangle", i * trianglesPerDraw);
        Graphics.RenderMeshIndirect(draw, triangleBatch, birdArgs, 1, i);
      }
      return;
    }
    draw.matProps.SetInteger("culled", 0);
    Graphics.RenderPrimitives(draw, MeshTopology.Triangles, numBoids * (birds ? trianglesPerBird * 3 : triangleMesh.vertexCount));
  }

  void SetupBirdDraws()
  {
    shadowMaterial = new Material(Resources.Load<Shader>("BirdShadows"));
    // Both wing roots are shared, shading seven vertices per bird.
    int[] corners = { 0, 1, 2, 3, 4, 5, 3, 4, 8 };
    var indices = new ushort[birdsPerBatch * corners.Length];
    for (int i = 0; i < indices.Length; i++)
    {
      indices[i] = (ushort)(i / corners.Length * corners.Length + corners[i % corners.Length]);
    }
    shadowIndices = new GraphicsBuffer(GraphicsBuffer.Target.Index, indices.Length, sizeof(ushort));
    shadowIndices.SetData(indices);

    shadowBounds = new Bounds[shadowSlices];
    var args = new GraphicsBuffer.IndirectDrawIndexedArgs[shadowSlices];
    float scale = boidMaterial.GetFloat("_Scale");
    for (int i = 0; i < shadowSlices; i++)
    {
      args[i].indexCountPerInstance = (uint)indices.Length;
      float z0 = (i * gridDimZ / shadowSlices - gridDimZ / 2) * gridCellSize;
      float z1 = ((i + 1) * gridDimZ / shadowSlices - gridDimZ / 2) * gridCellSize;
      shadowBounds[i] = new Bounds(new Vector3(0, 0, (z0 + z1) * 0.5f),
        new Vector3(rp.worldBounds.size.x, rp.worldBounds.size.y, z1 - z0 + 2 * scale));
    }
    shadowArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
      shadowSlices, GraphicsBuffer.IndirectDrawIndexedArgs.size);
    shadowArgs.SetData(args);

    // A mesh of loose triangles: the vertex shader looks up which bird each one belongs to
    var meshIndices = new uint[Mathf.Min(numBoids * trianglesPerBird, trianglesPerDraw) * 3];
    for (int i = 0; i < meshIndices.Length; i++)
    {
      meshIndices[i] = (uint)i;
    }
    var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
    triangleBatch = new Mesh();
    triangleBatch.SetVertexBufferParams(meshIndices.Length,
      new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.UNorm8, 4));
    triangleBatch.SetIndexBufferParams(meshIndices.Length, IndexFormat.UInt32);
    triangleBatch.SetIndexBufferData(meshIndices, 0, 0, meshIndices.Length, flags);
    triangleBatch.subMeshCount = 1;
    triangleBatch.SetSubMesh(0, new SubMeshDescriptor(0, meshIndices.Length), flags);
    triangleBatch.bounds = rp.worldBounds;
    triangleBatch.UploadMeshData(true);

    var draws = new GraphicsBuffer.IndirectDrawIndexedArgs[(numBoids * trianglesPerBird - 1) / trianglesPerDraw + 1];
    System.Array.Fill(draws, new GraphicsBuffer.IndirectDrawIndexedArgs { instanceCount = 1 });
    birdArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Raw,
      draws.Length, GraphicsBuffer.IndirectDrawIndexedArgs.size);
    birdArgs.SetData(draws);
    triangleCount = new ComputeBuffer(1, 4);
    triangleCount.SetData(new uint[1]);

    buildBirdArgsKernel = gridShader.FindKernel("BuildBirdArgs");
    gridShader.SetBuffer(cullBirdsKernel, "triangleCount", triangleCount);
    gridShader.SetBuffer(buildBirdArgsKernel, "triangleCount", triangleCount);
    gridShader.SetBuffer(buildBirdArgsKernel, "birdArgs", birdArgs);
    gridShader.SetInt("birdDraws", birdArgs.count);
    gridShader.SetInt("birdArgStride", birdArgs.stride);
    gridShader.SetInt("trianglesPerDraw", trianglesPerDraw);
    gridShader.SetFloat("birdScale", scale);

    buildShadowArgsKernel = gridShader.FindKernel("BuildShadowArgs");
    gridShader.SetBuffer(buildShadowArgsKernel, "shadowArgs", shadowArgs);
    gridShader.SetInt("shadowSlices", shadowSlices);
    gridShader.SetInt("shadowArgStride", shadowArgs.stride);
    gridShader.SetInt("birdsPerBatch", birdsPerBatch);
    rp.matProps.SetFloat("_Scale", scale);
    rp.matProps.SetInteger("numBoids", numBoids);
    rp.matProps.SetInteger("birdsPerBatch", birdsPerBatch);
  }

  void OnEnable()
  {
    RenderPipelineManager.beginCameraRendering += CullBirds;
  }

  void OnDisable()
  {
    RenderPipelineManager.beginCameraRendering -= CullBirds;
  }

  // Most birds are smaller than a pixel: list the triangles that cover a pixel centre in the view about to be drawn
  void CullBirds(ScriptableRenderContext context, Camera cam)
  {
    if (!birds || !useGpu || birdArgs == null)
    {
      return;
    }
    var half = new Vector3(cam.pixelWidth * 0.5f, cam.pixelHeight * 0.5f, 1);
    var toPixels = Matrix4x4.Translate(new Vector3(half.x, half.y, 0)) * Matrix4x4.Scale(half);
    gridShader.SetMatrix("worldToPixel", toPixels * cam.projectionMatrix * cam.worldToCameraMatrix);
    gridShader.SetVector("viewSize", new Vector2(cam.pixelWidth, cam.pixelHeight));
    gridShader.SetFloat("nearPlane", cam.orthographic ? 0 : cam.nearClipPlane);
    gridShader.Dispatch(cullBirdsKernel, boidGroupsX, boidGroupsY, 1);
    gridShader.Dispatch(buildBirdArgsKernel, 1, 1, 1);
  }

  void DrawBirdShadows()
  {
    gridShader.Dispatch(buildShadowArgsKernel, 1, 1, 1);
    var draw = rp;
    draw.material = shadowMaterial;
    draw.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
    int planeSize = gridDimX * gridDimY;
    for (int i = 0; i < shadowSlices; i++)
    {
      draw.worldBounds = shadowBounds[i];
      draw.matProps.SetInteger("firstCell", i * gridDimZ / shadowSlices * planeSize);
      draw.matProps.SetInteger("endCell", i + 1 == shadowSlices ? 0 : (i + 1) * gridDimZ / shadowSlices * planeSize);
      Graphics.RenderPrimitivesIndexedIndirect(draw, MeshTopology.Triangles, shadowIndices, shadowArgs, 1, i);
    }
  }

  // Generate Offsets (Prefix Sum)
  // Sum each block of cells, scan the sums, then scan each block starting from its sum
  void GenerateOffsets()
  {
    gridShader.Dispatch(sumBlocksKernel, blockGroupsX, blockGroupsY, 1);
    gridShader.Dispatch(scanSumsKernel, 1, 1, 1);
    gridShader.Dispatch(prefixSumKernel, blockGroupsX, blockGroupsY, 1);
  }

  // UpdateBoids reads boidBuffer and writes the next boids to boidBufferOut, both in grid order,
  // then they swap so boidBuffer holds the latest
  void SwapBoidBuffers()
  {
    (boidBuffer, boidBufferOut) = (boidBufferOut, boidBuffer);
    (cellBuffer, cellBufferOut) = (cellBufferOut, cellBuffer);
    (gridOffsetBuffer, nextOffsetBuffer) = (nextOffsetBuffer, gridOffsetBuffer);
    BindBoidBuffers();
  }

  void BindBoidBuffers()
  {
    if (shadowArgs != null)
    {
      gridShader.SetBuffer(buildShadowArgsKernel, "gridOffsetBuffer", gridOffsetBuffer);
      rp.matProps.SetBuffer("gridOffsets", gridOffsetBuffer);
    }
    gridShader.SetBuffer(updateGridKernel, "boids", boidBuffer);
    gridShader.SetBuffer(sortBoidsKernel, "boids", boidBuffer);
    gridShader.SetBuffer(sortBoidsKernel, "sortedBoids", boidBufferOut);
    gridShader.SetBuffer(sortBoidsKernel, "nextCells", cellBufferOut);
    gridShader.SetBuffer(sortBoidsKernel, "gridOffsetBuffer", nextOffsetBuffer);
    gridShader.SetBuffer(prefixSumKernel, "gridOffsetBuffer", nextOffsetBuffer);
    boidComputeShader.SetBuffer(updateBoidsKernel, "boidsIn", boidBuffer);
    boidComputeShader.SetBuffer(updateBoidsKernel, "boidsOut", boidBufferOut);
    boidComputeShader.SetBuffer(updateBoidsKernel, "cells", cellBuffer);
    boidComputeShader.SetBuffer(updateBoidsKernel, "nextCells", cellBufferOut);
    boidComputeShader.SetBuffer(updateBoidsKernel, "gridOffsetBuffer", gridOffsetBuffer);
    boidComputeShader.SetBuffer(updateBoidsKernel, "nextOffsets", nextOffsetBuffer);
    rp.matProps.SetBuffer("boids", boidBuffer);
    // Free until the next step, so the visible triangles go there
    gridShader.SetBuffer(cullBirdsKernel, "boids", boidBuffer);
    gridShader.SetBuffer(cullBirdsKernel, "triangles", boidBufferOut);
    rp.matProps.SetBuffer("triangles", boidBufferOut);
  }

  float3 Pull(Boid3D boid, float deltaTime)
  {
    float alignment = alignmentFactor * deltaTime;
    float cohesion = cohesionFactor * deltaTime * (1 - alignment);
    return boid.vel * alignment + boid.pos * cohesion;
  }

  void MergedBehaviours(ref Boid3D boid, float deltaTime)
  {
    float3 pull = float3.zero;
    float3 close = float3.zero;
    int neighbours = 0;

    int gridCell = GetGridID(boid.pos);
    int zStep = gridDimX * gridDimY;

    for (int z = gridCell - zStep; z <= gridCell + zStep; z += zStep)
    {
      for (int y = z - gridDimX; y <= z + gridDimX; y += gridDimX)
      {
        int start = gridOffsets[y - 2];
        int end = gridOffsets[y + 3];
        for (int i = start; i < end; i++)
        {
          Boid3D other = boidsTemp[i];
          var diff = boid.pos - other.pos;
          var distanceSq = math.dot(diff, diff);
          if (distanceSq < minDistanceSq)
          {
            close += diff * (1 / math.max(distanceSq, 1e-20f) - invMinDistanceSq);
          }
          if (distanceSq < visualRangeSq)
          {
            pull += Pull(other, deltaTime);
            neighbours++;
          }
        }
      }
    }

    if (neighbours > 1)
    {
      boid.vel += (pull - neighbours * Pull(boid, deltaTime)) / (neighbours - 1);
    }

    boid.vel += close * (separationFactor * deltaTime);
  }

  void LimitSpeed(ref Boid3D boid)
  {
    var speed = math.length(boid.vel);
    var clampedSpeed = Mathf.Clamp(speed, minSpeed, maxSpeed);
    boid.vel *= clampedSpeed / speed;
  }

  void KeepInBounds(ref Boid3D boid, float deltaTime)
  {
    var outside = math.step(new float3(xBound, yBound, zBound), math.abs(boid.pos));
    boid.vel -= math.sign(boid.pos) * outside * (turnSpeed * deltaTime);
  }

  int GetGridID(float3 pos)
  {
    int boidx = Mathf.FloorToInt(pos.x / gridCellSize * 2 + gridDimX / 2);
    int boidy = Mathf.FloorToInt(pos.y / gridCellSize + gridDimY / 2);
    int boidz = Mathf.FloorToInt(pos.z / gridCellSize + gridDimZ / 2);
    return (gridDimY * gridDimX * boidz) + (gridDimX * boidy) + boidx;
  }

  void ClearGrid()
  {
    System.Array.Clear(gridOffsets, 0, gridOffsets.Length);
  }

  void UpdateGrid()
  {
    for (int i = 0; i < numBoids; i++)
    {
      int cell = GetGridID(boids[i].pos);
      grid[i].x = cell;
      grid[i].y = gridOffsets[cell];
      gridOffsets[cell]++;
    }
  }

  void GenerateGridOffsets()
  {
    var running = 0;
    for (int i = 1; i < gridTotalCells; i++)
    {
      var count = gridOffsets[i];
      gridOffsets[i] = running;
      running += count;
    }
  }

  void RearrangeBoids()
  {
    for (int i = 0; i < numBoids; i++)
    {
      int gridID = grid[i].x;
      int cellOffset = grid[i].y;
      int index = gridOffsets[gridID] + cellOffset;
      boidsTemp[index] = boids[i];
    }
  }

  void SetNumBoids(int count)
  {
    pendingNumBoids = count;
  }

  void SetBirds(bool enabled)
  {
    birds = enabled;
  }

  void SetGpu(bool gpu)
  {
    useGpu = gpu;

    if (useGpu)
    {
      gridDirty = true;
      return;
    }

    // Too many boids for the CPU arrays, start over at the CPU limit
    if (numBoids > cpuLimit)
    {
      SetNumBoids(cpuLimit);
      return;
    }

    // WebGPU can only read back synchronously with JSPI (Unity 6.7+). A failed read leaves the array zeroed, and real
    // boids never stop, so then the CPU carries on from its last state
    var gpuBoids = new Boid3D[numBoids];
    boidBuffer.GetData(gpuBoids);
    if (math.any(gpuBoids[0].vel != 0))
    {
      boids.CopyFrom(gpuBoids);
    }
  }

  // Groups of groupSize covering count boids or cells, spilling into a second dimension past 65535 groups
  (int x, int y) DispatchGroups(int count, int groupSize)
  {
    int groups = (count + groupSize - 1) / groupSize;
    int y = Mathf.Max(1, Mathf.CeilToInt(groups / 65535f));
    return (Mathf.CeilToInt(groups / (float)y), y);
  }

  void OnDestroy()
  {
    if(boids.IsCreated)
    {
      boids.Dispose();
      boidsTemp.Dispose();
    }
    boidBuffer.Release();
    boidBufferOut.Release();
    cellBuffer.Release();
    cellBufferOut.Release();
    gridOffsetBuffer.Release();
    nextOffsetBuffer.Release();
    gridOffsetBufferIn.Release();
    gridSumsBuffer.Release();
    meshPositions.Release();
    meshNormals.Release();
    shadowIndices?.Release();
    shadowArgs?.Release();
    birdArgs?.Release();
    triangleCount?.Release();
    shadowIndices = shadowArgs = birdArgs = null;
    triangleCount = null;
    Destroy(shadowMaterial);
    Destroy(triangleBatch);
    Destroy(birdMaterial);
  }
}
