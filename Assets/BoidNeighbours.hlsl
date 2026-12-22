// The index buffer is sorted by cell. Each group visits the same row offsets,
// so threads with overlapping search ranges can share one tile.
#ifdef BOIDS_3D
typedef float3 BoidVector;
// As big as it goes: past 5,376 bytes of groupshared memory, an RTX 4070 slows down
#define tileSize 222
static const int zRadius = 1;
#else
typedef float2 BoidVector;
#define tileSize 192
static const int zRadius = 0;
#endif
#define stagePasses ((tileSize + searchBlockSize - 1) / searchBlockSize)

groupshared float4 tile[tileSize];
#ifdef BOIDS_3D
groupshared float2 tileVelYZ[tileSize];
#endif

void StoreTile(uint k, Boid other) {
#ifdef BOIDS_3D
  tile[k] = float4(other.pos, other.vel.x);
  tileVelYZ[k] = other.vel.yz;
#else
  tile[k] = float4(other.pos, other.vel);
#endif
}

Boid LoadTile(uint k) {
  float4 data = tile[k];
  Boid other;
#ifdef BOIDS_3D
  other.pos = data.xyz;
  other.vel = float3(data.w, tileVelYZ[k]);
#else
  other.pos = data.xy;
  other.vel = data.zw;
#endif
  return other;
}

void AddNeighbour(BoidVector pos, BoidVector otherPos, BoidVector otherVel,
                  inout BoidVector center, inout BoidVector close, inout BoidVector avgVel, inout uint neighbours) {
  BoidVector diff = pos - otherPos;
  float distSq = dot(diff, diff);
  bool visible = distSq > 0 && distSq < visualRangeSq;
  if (visible && distSq < minDistanceSq) {
    close += diff * (1.0 / distSq - invMinDistanceSq);
  }
  if (visible) {
    center += otherPos;
    avgVel += otherVel;
    neighbours++;
  }
}

void MergedBehaviours(inout Boid boid, uint localID) {
  BoidVector center = 0;
  BoidVector close = 0;
  BoidVector avgVel = 0;
  uint neighbours = 0;

  uint cell = getGridID(boid);
  ShareCellRange(cell, localID);
  uint zStep = gridDimX * gridDimY;

#ifdef BOIDS_3D
  [loop]
  for (int z = -zRadius; z <= zRadius; z++)
#else
  const int z = 0;
#endif
  {
    [loop]
    for (int y = -1; y <= 1; y++) {
      uint row = z * zStep + y * gridDimX;
      uint start = gridOffsetBuffer[cell + row - 2];
      uint end = gridOffsetBuffer[cell + row + 3];
      uint tileStart = gridOffsetBuffer[firstCell + row - 2];
      uint tileCount = min(gridOffsetBuffer[lastCell + row + 3] - tileStart, (uint)tileSize);

      // Let every lane finish reading the previous tile before reusing it.
      if (z != -zRadius || y != -1) {
        GroupMemoryBarrierWithGroupSync();
      }

      // Reuse the shared prefix even when the full row exceeds the tile.
      [loop]
      for (uint s = 0; s < stagePasses; s++) {
        uint k = localID + s * searchBlockSize;
        if (k < tileCount) {
          Boid other = boidsIn[sortedIndices[tileStart + k]];
          StoreTile(k, other);
        }
      }
      GroupMemoryBarrierWithGroupSync();

      {
        uint j = min(start - tileStart, (uint)tileSize);
        uint tileEnd = min(end - tileStart, (uint)tileSize);
        for (; j + 3 < tileEnd; j += 4) {
          Boid o0 = LoadTile(j);
          Boid o1 = LoadTile(j + 1);
          Boid o2 = LoadTile(j + 2);
          Boid o3 = LoadTile(j + 3);
          AddNeighbour(boid.pos, o0.pos, o0.vel, center, close, avgVel, neighbours);
          AddNeighbour(boid.pos, o1.pos, o1.vel, center, close, avgVel, neighbours);
          AddNeighbour(boid.pos, o2.pos, o2.vel, center, close, avgVel, neighbours);
          AddNeighbour(boid.pos, o3.pos, o3.vel, center, close, avgVel, neighbours);
        }
        // At most three entries remain. Clamp the reads and use this boid's
        // position for missing entries so their distance is zero.
        // When tileEnd is zero, j is also zero. The unsigned subtraction
        // wraps and the three masked reads stay at indices 0, 1 and 2.
        uint last = tileEnd - 1;
        uint j0 = min(j, last);
        uint j1 = min(j + 1, last);
        uint j2 = min(j + 2, last);
        Boid o0 = LoadTile(j0);
        Boid o1 = LoadTile(j1);
        Boid o2 = LoadTile(j2);
        AddNeighbour(boid.pos, j < tileEnd ? o0.pos : boid.pos, o0.vel, center, close, avgVel, neighbours);
        AddNeighbour(boid.pos, j + 1 < tileEnd ? o1.pos : boid.pos, o1.vel, center, close, avgVel, neighbours);
        AddNeighbour(boid.pos, j + 2 < tileEnd ? o2.pos : boid.pos, o2.vel, center, close, avgVel, neighbours);
      }

      // Continue in grid order, loading only this boid's uncached suffix.
      if (end - tileStart > tileSize) {
        uint j = max(start, tileStart + tileSize);
        for (; j + 3 < end; j += 4) {
          Boid o0 = boidsIn[sortedIndices[j]];
          Boid o1 = boidsIn[sortedIndices[j + 1]];
          Boid o2 = boidsIn[sortedIndices[j + 2]];
          Boid o3 = boidsIn[sortedIndices[j + 3]];
          AddNeighbour(boid.pos, o0.pos, o0.vel, center, close, avgVel, neighbours);
          AddNeighbour(boid.pos, o1.pos, o1.vel, center, close, avgVel, neighbours);
          AddNeighbour(boid.pos, o2.pos, o2.vel, center, close, avgVel, neighbours);
          AddNeighbour(boid.pos, o3.pos, o3.vel, center, close, avgVel, neighbours);
        }
        for (; j < end; j++) {
          Boid other = boidsIn[sortedIndices[j]];
          AddNeighbour(boid.pos, other.pos, other.vel, center, close, avgVel, neighbours);
        }
      }
    }
  }

  if (neighbours > 0) {
    float invNeighbours = 1.0 / neighbours;
    center *= invNeighbours;
    avgVel *= invNeighbours;

    boid.vel += (center - boid.pos) * (cohesionFactor * deltaTime);
    boid.vel += (avgVel - boid.vel) * (alignmentFactor * deltaTime);
  }

  boid.vel += close * (separationFactor * deltaTime);
}
