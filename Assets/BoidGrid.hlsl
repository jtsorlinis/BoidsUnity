float gridInverseCellSize;
uint gridDimX;
uint gridDimY;

#ifdef BOIDS_3D
uint gridDimZ;
struct Boid {
  float3 pos;
  float3 vel;
};
#else
struct Boid {
  float2 pos;
  float2 vel;
};
#endif

uint getGridID(Boid boid) {
  int x = (int)floor(boid.pos.x * gridInverseCellSize * 2) + (int)(gridDimX / 2);
  int y = (int)floor(boid.pos.y * gridInverseCellSize) + (int)(gridDimY / 2);
#ifdef BOIDS_3D
  int z = (int)floor(boid.pos.z * gridInverseCellSize) + (int)(gridDimZ / 2);
  y += gridDimY * z;
#endif
  return gridDimX * y + x;
}

RWStructuredBuffer<uint> gridBuffer;
static const uint cellBits = 26;
static const uint cellMask = (1u << cellBits) - 1u;
static const uint overflowRank = 0xffffffffu >> cellBits;

uint PackSlot(uint cell, uint rank) {
  return rank >= overflowRank || cell > cellMask
    ? rank | (overflowRank << cellBits)
    : cell | (rank << cellBits);
}

#ifdef GRID_SORT
StructuredBuffer<Boid> boids;

uint2 UnpackSlot(uint i) {
  uint slot = gridBuffer[i];
  uint cell = slot & cellMask;
  uint rank = slot >> cellBits;
  [branch]
  if (rank == overflowRank) {
    rank = cell;
    cell = getGridID(boids[i]);
  }
  return uint2(cell, rank);
}
#else
#define searchBlockSize 64
groupshared uint firstCell;
groupshared uint lastCell;

void ShareCellRange(uint cell, uint localID) {
  if (localID == 0) firstCell = cell;
  if (localID == searchBlockSize - 1) lastCell = cell;
  GroupMemoryBarrierWithGroupSync();
}
#endif
