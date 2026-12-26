using UnityEngine;
using UnityEngine.UI;
using Unity.Collections;
using Unity.Mathematics;

struct Boid
{
  public float2 pos;
  public float2 vel;
}

public class Main2D : MonoBehaviour
{
  // Grid cells per prefix sum group, the shader's blockCells
  const int blockCells = 1024;
  const int boidBlockSize = 256;
  const int searchBlockSize = 64;
  const int clearBlockSize = 8;

  [Header("Performance")]
  [SerializeField] int numBoids = 500;
  int pendingNumBoids;
  bool useGpu = false;

  [Header("Settings")]
  [SerializeField] float maxSpeed = 2;
  [SerializeField] float edgeMargin = .5f;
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
  [SerializeField] ComputeShader boidShader;
  [SerializeField] ComputeShader rasterShader;
  [SerializeField] ComputeShader gridShader;

  float minSpeed;
  float turnSpeed;

  NativeArray<Boid> boids;
  NativeArray<Boid> boidsTemp;

  int updateBoidsKernel, generateBoidsKernel;
  int updateGridKernel, clearGridKernel, sumBlocksKernel, scanSumsKernel, prefixSumKernel, sortBoidsKernel;
  int clearRasterKernel, rasterizeBoidsKernel;
  int blocks;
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
  NativeArray<int2> grid;
  NativeArray<int> gridOffsets;
  int gridDimY, gridDimX, gridTotalCells;
  float gridCellSize;
  float2 gridEdge;
  bool gridDirty;
  float nextDeltaTime;

  float xBound, yBound;
  RenderTexture rasterTarget;
  RawImage rasterImage;

  const int cpuLimit = 1 << 16;
  // Highest count the slider offers (about 67M)
  const int gpuLimit = 67107840;

  void Awake()
  {
    ui.SetLimits(cpuLimit, gpuLimit);
    ui.SetGpu(useGpu);
    ui.NumBoidsChanged += SetNumBoids;
    ui.GpuChanged += SetGpu;

    // Full screen canvas just for the boid raster, drawn underneath the UI Toolkit panel
    var rasterCanvas = new GameObject("BoidRasterCanvas", typeof(Canvas)).GetComponent<Canvas>();
    rasterCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
    rasterCanvas.sortingOrder = -1;
    rasterImage = new GameObject("BoidRasterOutput", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage)).GetComponent<RawImage>();
    rasterImage.transform.SetParent(rasterCanvas.transform, false);
    rasterImage.raycastTarget = false;
    var rect = rasterImage.rectTransform;
    rect.anchorMin = Vector2.zero;
    rect.anchorMax = Vector2.one;
    rect.offsetMin = Vector2.zero;
    rect.offsetMax = Vector2.zero;
  }

  // Start is called before the first frame update
  void Start()
  {
    // Zoom camera based on number of boids
    GetComponent<MoveCamera2D>().ResetView(Mathf.Max(2, Mathf.Sqrt(numBoids) / 10 + edgeMargin));

    ui.SetNumBoids(numBoids);
    xBound = Camera.main.orthographicSize * Camera.main.aspect - edgeMargin;
    yBound = Camera.main.orthographicSize - edgeMargin;
    turnSpeed = maxSpeed * 3;
    minSpeed = maxSpeed * 0.75f;

    // Get kernel IDs
    updateBoidsKernel = boidShader.FindKernel("UpdateBoids");
    generateBoidsKernel = boidShader.FindKernel("GenerateBoids");
    clearRasterKernel = rasterShader.FindKernel("ClearRaster");
    rasterizeBoidsKernel = rasterShader.FindKernel("RasterizeBoids");
    updateGridKernel = gridShader.FindKernel("UpdateGrid");
    clearGridKernel = gridShader.FindKernel("ClearGrid");
    sumBlocksKernel = gridShader.FindKernel("SumBlocks");
    scanSumsKernel = gridShader.FindKernel("ScanSums");
    prefixSumKernel = gridShader.FindKernel("PrefixSum");
    sortBoidsKernel = gridShader.FindKernel("SortBoids");

    (boidGroupsX, boidGroupsY) = DispatchGroups(numBoids, boidBlockSize);
    boidShader.SetInt("boidStride", boidGroupsX * boidBlockSize);
    gridShader.SetInt("boidStride", boidGroupsX * boidBlockSize);
    rasterShader.SetInt("boidStride", boidGroupsX * boidBlockSize);
    (updateGroupsX, updateGroupsY) = DispatchGroups(numBoids, searchBlockSize);
    boidShader.SetInt("updateGroupsX", updateGroupsX);

    // Setup compute buffer
    boidBuffer = new ComputeBuffer(numBoids, 16);
    boidBufferOut = new ComputeBuffer(numBoids, 16);
    boidShader.SetInt("numBoids", numBoids);
    boidShader.SetFloat("maxSpeed", maxSpeed);
    boidShader.SetFloat("minSpeed", minSpeed);
    boidShader.SetFloat("visualRangeSq", visualRangeSq);
    boidShader.SetFloat("minDistanceSq", minDistanceSq);
    boidShader.SetFloat("invMinDistanceSq", invMinDistanceSq);
    boidShader.SetFloat("turnSpeed", turnSpeed);
    boidShader.SetFloat("xBound", xBound);
    boidShader.SetFloat("yBound", yBound);
    boidShader.SetFloat("cohesionFactor", cohesionFactor);
    boidShader.SetFloat("separationFactor", separationFactor);
    boidShader.SetFloat("alignmentFactor", alignmentFactor);
    rasterShader.SetInt("numBoids", numBoids);

    // Spatial grid setup
    gridCellSize = visualRange;
    // Cells are half as wide in x
    gridDimX = (Mathf.FloorToInt(xBound * 2 / gridCellSize) + 30) * 2;
    gridDimY = Mathf.FloorToInt(yBound * 2 / gridCellSize) + 30;
    gridTotalCells = gridDimX * gridDimY;
    // Boids can't move further out, so that the search never leaves the grid
    gridEdge = new float2(gridDimX / 4 - 2, gridDimY / 2 - 2) * gridCellSize;

    // Generate boids (and the grid) on GPU if over CPU limit
    if (numBoids <= cpuLimit)
    {
      // Populate initial boids
      boids = new NativeArray<Boid>(numBoids, Allocator.Persistent);
      boidsTemp = new NativeArray<Boid>(numBoids, Allocator.Persistent);
      grid = new NativeArray<int2>(numBoids, Allocator.Persistent);
      gridOffsets = new NativeArray<int>(gridTotalCells, Allocator.Persistent);
      for (int i = 0; i < numBoids; i++)
      {
        var pos = new float2(UnityEngine.Random.Range(-xBound, xBound), UnityEngine.Random.Range(-yBound, yBound));
        var vel = new float2(UnityEngine.Random.Range(-maxSpeed, maxSpeed), UnityEngine.Random.Range(-maxSpeed, maxSpeed));
        var boid = new Boid();
        boid.pos = pos;
        boid.vel = vel;
        boids[i] = boid;
      }
      boidBuffer.SetData(boids);
    }
    else
    {
      boidShader.SetBuffer(generateBoidsKernel, "boidsOut", boidBuffer);
      boidShader.SetInt("randSeed", UnityEngine.Random.Range(0, int.MaxValue));
      boidShader.Dispatch(generateBoidsKernel, boidGroupsX, boidGroupsY, 1);
    }

    CreateRasterTarget();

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
    gridShader.SetVector("gridEdge", (Vector2)gridEdge);
    gridShader.SetInt("gridTotalCells", gridTotalCells);
    gridShader.SetInt("blocks", blocks);
    gridShader.SetInt("blockGroupsX", blockGroupsX);

    boidShader.SetBuffer(updateBoidsKernel, "gridOffsetBufferIn", gridOffsetBufferIn);
    boidShader.SetFloat("gridInverseCellSize", 1.0f / gridCellSize);
    boidShader.SetInt("gridDimY", gridDimY);
    boidShader.SetInt("gridDimX", gridDimX);
    boidShader.SetVector("gridEdge", (Vector2)gridEdge);
    BindBoidBuffers();
    gridDirty = true;
  }

  // Update is called once per frame
  void Update()
  {
    // Restart here rather than from the UI callback, which can run after this frame's dispatches
    // and free the buffers they use before the frame renders
    if (pendingNumBoids > 0)
    {
      numBoids = Mathf.Min(pendingNumBoids, useGpu ? gpuLimit : cpuLimit);
      pendingNumBoids = 0;
      OnDestroy();
      Start();
    }

    PrepareRaster();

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

      boidShader.SetFloat("deltaTime", nextDeltaTime);
      nextDeltaTime = Time.deltaTime;
      boidShader.SetFloat("nextDeltaTime", nextDeltaTime);

      GenerateOffsets();

      // Compute boid behaviours (and draw the boids)
      boidShader.Dispatch(updateBoidsKernel, updateGroupsX, updateGroupsY, 1);
      SwapBoidBuffers();
    }
    else // CPU
    {
      // Spatial grid
      ClearGrid();
      UpdateGrid();
      GenerateGridOffsets();
      RearrangeBoids();

      float deltaTime = Time.deltaTime;
      float2 edge = gridEdge;
      for (int i = 0; i < numBoids; i++)
      {
        var boid = boidsTemp[i];
        MergedBehaviours(ref boid, deltaTime);
        LimitSpeed(ref boid);
        KeepInBounds(ref boid, deltaTime);

        // Update boid position
        boid.pos = math.clamp(boid.pos + boid.vel * deltaTime, -edge, edge);
        boids[i] = boid;
      }

      // Send data to gpu buffer
      boidBuffer.SetData(boids);
      rasterShader.Dispatch(rasterizeBoidsKernel, boidGroupsX, boidGroupsY, 1);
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
    gridShader.SetBuffer(updateGridKernel, "boids", boidBuffer);
    gridShader.SetBuffer(sortBoidsKernel, "boids", boidBuffer);
    gridShader.SetBuffer(sortBoidsKernel, "sortedBoids", boidBufferOut);
    gridShader.SetBuffer(sortBoidsKernel, "nextCells", cellBufferOut);
    gridShader.SetBuffer(sortBoidsKernel, "gridOffsetBuffer", nextOffsetBuffer);
    gridShader.SetBuffer(prefixSumKernel, "gridOffsetBuffer", nextOffsetBuffer);
    boidShader.SetBuffer(updateBoidsKernel, "boidsIn", boidBuffer);
    boidShader.SetBuffer(updateBoidsKernel, "boidsOut", boidBufferOut);
    boidShader.SetBuffer(updateBoidsKernel, "cells", cellBuffer);
    boidShader.SetBuffer(updateBoidsKernel, "nextCells", cellBufferOut);
    boidShader.SetBuffer(updateBoidsKernel, "gridOffsetBuffer", gridOffsetBuffer);
    boidShader.SetBuffer(updateBoidsKernel, "nextOffsets", nextOffsetBuffer);
    rasterShader.SetBuffer(rasterizeBoidsKernel, "boids", boidBuffer);
  }

  void PrepareRaster()
  {
    var cam = Camera.main;
    if (rasterTarget.width != Mathf.Max(1, Screen.width) || rasterTarget.height != Mathf.Max(1, Screen.height))
    {
      ReleaseRasterTarget();
      CreateRasterTarget();
    }

    SetCameraParams(rasterShader, cam);
    SetCameraParams(boidShader, cam);
    rasterShader.SetVector("backgroundColor", cam.backgroundColor);

    rasterShader.Dispatch(clearRasterKernel,
      Mathf.CeilToInt(rasterTarget.width / (float)clearBlockSize),
      Mathf.CeilToInt(rasterTarget.height / (float)clearBlockSize),
      1);
  }

  // Screen sized target the boids are drawn into, shown by the full screen RawImage
  void CreateRasterTarget()
  {
    rasterTarget = new RenderTexture(Mathf.Max(1, Screen.width), Mathf.Max(1, Screen.height), 0, RenderTextureFormat.ARGB32)
    {
      enableRandomWrite = true,
      filterMode = FilterMode.Bilinear,
      wrapMode = TextureWrapMode.Clamp
    };
    rasterTarget.Create();
    rasterShader.SetTexture(clearRasterKernel, "rasterTarget", rasterTarget);
    rasterShader.SetTexture(rasterizeBoidsKernel, "rasterTarget", rasterTarget);
    boidShader.SetTexture(updateBoidsKernel, "rasterTarget", rasterTarget);
    rasterImage.texture = rasterTarget;
  }

  void ReleaseRasterTarget()
  {
    if (rasterImage != null)
    {
      rasterImage.texture = null;
    }
    rasterTarget.Release();
    Destroy(rasterTarget);
  }

  void SetCameraParams(ComputeShader shader, Camera cam)
  {
    shader.SetInt("rasterWidth", rasterTarget.width);
    shader.SetInt("rasterHeight", rasterTarget.height);
    shader.SetVector("cameraCenter", cam.transform.position);
    shader.SetFloat("orthographicSize", cam.orthographicSize);
    shader.SetFloat("cameraAspect", cam.aspect);
  }

  float2 Pull(Boid boid, float deltaTime)
  {
    float alignment = alignmentFactor * deltaTime;
    float cohesion = cohesionFactor * deltaTime * (1 - alignment);
    return boid.vel * alignment + boid.pos * cohesion;
  }

  void MergedBehaviours(ref Boid boid, float deltaTime)
  {
    float2 pull = float2.zero;
    float2 close = float2.zero;
    int neighbours = 0;

    int gridCell = GetGridID(boid.pos);

    for (int y = gridCell - gridDimX; y <= gridCell + gridDimX; y += gridDimX)
    {
      int start = gridOffsets[y - 2];
      int end = gridOffsets[y + 3];
      for (int i = start; i < end; i++)
      {
        Boid other = boidsTemp[i];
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

    if (neighbours > 1)
    {
      boid.vel += (pull - neighbours * Pull(boid, deltaTime)) / (neighbours - 1);
    }

    boid.vel += close * (separationFactor * deltaTime);
  }

  void LimitSpeed(ref Boid boid)
  {
    var speed = math.max(math.length(boid.vel), 1e-20f);
    var clampedSpeed = Mathf.Clamp(speed, minSpeed, maxSpeed);
    boid.vel *= clampedSpeed / speed;
  }

  // Keep boids on screen
  void KeepInBounds(ref Boid boid, float deltaTime)
  {
    var outside = math.step(new float2(xBound, yBound), math.abs(boid.pos));
    boid.vel -= math.sign(boid.pos) * outside * (turnSpeed * deltaTime);
  }

  int GetGridID(float2 pos)
  {
    int gridX = Mathf.FloorToInt(pos.x / gridCellSize * 2 + gridDimX / 2);
    int gridY = Mathf.FloorToInt(pos.y / gridCellSize + gridDimY / 2);
    return (gridDimX * gridY) + gridX;
  }

  void ClearGrid()
  {
    gridOffsets.AsSpan().Clear();
  }

  void UpdateGrid()
  {
    for (int i = 0; i < numBoids; i++)
    {
      int cell = GetGridID(boids[i].pos);
      grid[i] = new int2(cell, gridOffsets[cell]);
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
    var gpuBoids = new Boid[numBoids];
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
    if (boids.IsCreated)
    {
      boids.Dispose();
      boidsTemp.Dispose();
      grid.Dispose();
      gridOffsets.Dispose();
    }

    boidBuffer.Release();
    boidBufferOut.Release();
    cellBuffer.Release();
    cellBufferOut.Release();
    gridOffsetBuffer.Release();
    nextOffsetBuffer.Release();
    gridOffsetBufferIn.Release();
    gridSumsBuffer.Release();
    ReleaseRasterTarget();
  }
}
