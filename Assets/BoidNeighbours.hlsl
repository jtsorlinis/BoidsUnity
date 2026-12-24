// The index buffer is sorted by cell. Each group visits the same row offsets,
// so threads with overlapping search ranges can share one tile.
#ifdef BOIDS_3D
typedef float3 BoidVector;
// As big as it goes: past 5,376 bytes of groupshared memory, an RTX 4070 slows down
#define tileSize 222
static const uint rowCount = 9;
static const int zRadius = 1;
#else
typedef float2 BoidVector;
#define tileSize 192
static const uint rowCount = 3;
static const int zRadius = 0;
#endif
#define stagePasses ((tileSize + searchBlockSize - 1) / searchBlockSize)
static const float farAway = 1e18;

groupshared uint firstCell;
groupshared uint rowStart;
groupshared uint rowEnd;
groupshared float4 tile[tileSize];
#ifdef BOIDS_3D
groupshared float2 tilePullYZ[tileSize];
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

void AddNeighbour(BoidVector pos, BoidVector otherPos, BoidVector otherPull,
                  inout BoidVector pull, inout BoidVector close, inout uint neighbours) {
  BoidVector diff = pos - otherPos;
  float distSq = dot(diff, diff);
  bool visible = distSq < visualRangeSq;
  if (distSq < minDistanceSq) {
    close += diff * (1.0 / max(distSq, 1e-20) - invMinDistanceSq);
  }
  if (visible) {
    pull += otherPull;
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
  GroupMemoryBarrierWithGroupSync();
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
    GroupMemoryBarrierWithGroupSync();

    if (row + 1 < rowCount) rowCell += row % 3 == 2 ? zStep - 2 * gridDimX : gridDimX;
    uint nextStart = gridOffsetBuffer[rowCell - 2];
    uint nextEnd = gridOffsetBuffer[rowCell + 3];

    uint j = min(start - tileStart, (uint)tileSize);
    uint tileEnd = min(end - tileStart, (uint)tileSize);
    for (; j + 3 < tileEnd; j += 4) {
      AddNeighbours(boid.pos, LoadTile(j), LoadTile(j + 1), LoadTile(j + 2), LoadTile(j + 3),
                    pull, close, neighbours);
    }
    // At most three entries remain. Clamp the reads and move missing entries out of range.
    // When tileEnd is zero, j is also zero. The unsigned subtraction
    // wraps and the three masked reads stay at indices 0, 1 and 2.
    uint last = tileEnd - 1;
    uint j0 = min(j, last);
    uint j1 = min(j + 1, last);
    uint j2 = min(j + 2, last);
    Neighbour o0 = LoadTile(j0);
    Neighbour o1 = LoadTile(j1);
    Neighbour o2 = LoadTile(j2);
    AddNeighbour(boid.pos, j < tileEnd ? o0.pos : farAway, o0.pull, pull, close, neighbours);
    AddNeighbour(boid.pos, j + 1 < tileEnd ? o1.pos : farAway, o1.pull, pull, close, neighbours);
    AddNeighbour(boid.pos, j + 2 < tileEnd ? o2.pos : farAway, o2.pull, pull, close, neighbours);

    if (end - tileStart > tileSize) longRows |= rowBit;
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
      Neighbour other = LoadNeighbour(sortedIndices[j]);
      AddNeighbour(boid.pos, other.pos, other.pull, pull, close, neighbours);
    }
  }

  if (neighbours > 1) {
    boid.vel += (pull - neighbours * Pull(boid)) / (neighbours - 1);
  }

  boid.vel += close * (separationFactor * deltaTime);
}
