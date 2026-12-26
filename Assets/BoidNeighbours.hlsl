// The index buffer is sorted by cell. Each group visits the same row offsets,
// so threads with overlapping search ranges can share one tile.
#ifdef BOIDS_3D
typedef float3 BoidVector;
// As big as it goes: past 5,376 bytes of groupshared memory, an RTX 4070 slows down
#define tileSize 219
static const uint rowCount = 9;
static const int zRadius = 1;
#else
typedef float2 BoidVector;
#define tileSize 189
static const uint rowCount = 3;
static const int zRadius = 0;
#endif
#define tileSlots (tileSize + 3)
#define stagePasses ((tileSize + searchBlockSize - 1) / searchBlockSize)
static const float farAway = 1e18;

groupshared uint firstCell;
groupshared uint lastCell;
groupshared uint rowStart;
groupshared uint rowEnd;
groupshared float4 tile[tileSlots];
#ifdef BOIDS_3D
groupshared float2 tilePullYZ[tileSlots];
#endif

struct Neighbour {
  BoidVector pos;
  BoidVector pull;
};

BoidVector Pull(Boid boid) {
  float alignment = alignmentFactor * deltaTime;
  float cohesion = cohesionFactor * deltaTime * (1 - alignment);
  return boid.vel * alignment + boid.pos * cohesion;
}

Neighbour LoadNeighbour(uint index) {
  Boid boid = boidsIn[index];
  Neighbour other;
  other.pos = boid.pos;
  other.pull = Pull(boid);
  return other;
}

void StoreTile(uint k, Neighbour other) {
#ifdef BOIDS_3D
  tile[k] = float4(other.pos, other.pull.x);
  tilePullYZ[k] = other.pull.yz;
#else
  tile[k] = float4(other.pos, other.pull);
#endif
}

Neighbour LoadTile(uint k) {
  float4 data = tile[k];
  Neighbour other;
#ifdef BOIDS_3D
  other.pos = data.xyz;
  other.pull = float3(data.w, tilePullYZ[k]);
#else
  other.pos = data.xy;
  other.pull = data.zw;
#endif
  return other;
}

void AddNeighbour(BoidVector pos, Neighbour other,
                  inout BoidVector pull, inout BoidVector close, inout uint neighbours) {
  BoidVector diff = pos - other.pos;
  float distSq = dot(diff, diff);
  bool visible = distSq < visualRangeSq;
  if (distSq < minDistanceSq) {
    close += diff * (1.0 / max(distSq, 1e-20) - invMinDistanceSq);
  }
  if (visible) {
    pull += other.pull;
    neighbours++;
  }
}

void AddNeighbours(BoidVector pos, Neighbour o0, Neighbour o1, Neighbour o2, Neighbour o3,
                   inout BoidVector pull, inout BoidVector close, inout uint neighbours) {
  BoidVector d0 = pos - o0.pos;
  BoidVector d1 = pos - o1.pos;
  BoidVector d2 = pos - o2.pos;
  BoidVector d3 = pos - o3.pos;
  float4 distSq = float4(dot(d0, d0), dot(d1, d1), dot(d2, d2), dot(d3, d3));
  bool4 visible = distSq < visualRangeSq;
  bool4 near = distSq < minDistanceSq;
  [branch]
  if (any(near)) {
    float4 push = near ? 1.0 / max(distSq, 1e-20) - invMinDistanceSq : 0;
    close += d0 * push.x + d1 * push.y + d2 * push.z + d3 * push.w;
  }
  if (visible.x) { pull += o0.pull; neighbours++; }
  if (visible.y) { pull += o1.pull; neighbours++; }
  if (visible.z) { pull += o2.pull; neighbours++; }
  if (visible.w) { pull += o3.pull; neighbours++; }
}

void MergedBehaviours(inout Boid boid, uint localID) {
  BoidVector pull = 0;
  BoidVector close = 0;
  uint neighbours = 0;
  uint longRows = 0;
  uint rowBit = 1;

  uint cell = getGridID(boid);
  if (localID == 0) firstCell = cell;
  if (localID == searchBlockSize - 1) lastCell = cell;
  GroupMemoryBarrierWithGroupSync();
  bool sparse = lastCell - firstCell >= gridDimX - 6;
  uint zStep = gridDimX * gridDimY;
  uint rowCell = cell - gridDimX - zRadius * zStep;
  uint start = gridOffsetBuffer[rowCell - 2];
  uint end = gridOffsetBuffer[rowCell + 3];

  [loop]
  for (uint row = 0; row < rowCount; row++) {
    if (localID == 0) rowStart = start;
    if (localID == searchBlockSize - 1) rowEnd = end;
    GroupMemoryBarrierWithGroupSync();
    uint tileStart = rowStart;
    uint tileCount = min(rowEnd - tileStart, (uint)tileSize);

    [loop]
    for (uint s = 0; s < stagePasses; s++) {
      uint k = localID + s * searchBlockSize;
      if (k < tileCount) {
        StoreTile(k, LoadNeighbour(sortedIndices[tileStart + k]));
      }
    }
    if (localID < 3) {
      Neighbour none;
      none.pos = farAway;
      none.pull = 0;
      StoreTile(tileCount + localID, none);
    }
    GroupMemoryBarrierWithGroupSync();

    if (row < rowCount - 1) rowCell += row % 3 == 2 ? zStep - 2 * gridDimX : gridDimX;
    uint nextStart = gridOffsetBuffer[rowCell - 2];
    uint nextEnd = gridOffsetBuffer[rowCell + 3];

    uint tileEnd = min(end - tileStart, tileCount);
    uint j = min(start - tileStart, tileEnd);
    [branch]
    if (sparse) {
      [loop]
      for (; (tileEnd - j) & 3; j++) {
        AddNeighbour(boid.pos, LoadTile(j), pull, close, neighbours);
      }
    }
    uint paddedEnd = j + ((tileEnd - j + 3) & ~3);
    for (; j != paddedEnd; j += 4) {
      AddNeighbours(boid.pos, LoadTile(j), LoadTile(j + 1), LoadTile(j + 2), LoadTile(j + 3),
                    pull, close, neighbours);
    }
    if (end - tileStart > tileCount) longRows |= rowBit;
    rowBit <<= 1;
    start = nextStart;
    end = nextEnd;
  }

  [loop]
  while (longRows != 0) {
    uint row = firstbitlow(longRows);
    longRows &= longRows - 1;
#ifdef BOIDS_3D
    uint offset = ((int)(row / 3) - 1) * (int)zStep + ((int)(row % 3) - 1) * (int)gridDimX;
#else
    uint offset = ((int)row - 1) * (int)gridDimX;
#endif
    uint end = gridOffsetBuffer[cell + offset + 3];
    uint j = max(gridOffsetBuffer[cell + offset - 2], gridOffsetBuffer[firstCell + offset - 2] + tileSize);
    for (; j < end; j++) {
      AddNeighbour(boid.pos, LoadNeighbour(sortedIndices[j]), pull, close, neighbours);
    }
  }

  if (neighbours > 1) {
    boid.vel += (pull - neighbours * Pull(boid)) / (neighbours - 1);
  }

  boid.vel += close * (separationFactor * deltaTime);
}
