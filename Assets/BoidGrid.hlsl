float gridInverseCellSize;
uint gridDimX;
uint gridDimY;

#ifdef BOIDS_3D
uint gridDimZ;
typedef float3 BoidVector;
#else
typedef float2 BoidVector;
#endif

struct Boid {
  BoidVector pos;
  BoidVector vel;
};

uint getGridID(BoidVector pos) {
  int x = (int)floor(pos.x * gridInverseCellSize * 2) + (int)(gridDimX / 2);
  int y = (int)floor(pos.y * gridInverseCellSize) + (int)(gridDimY / 2);
#ifdef BOIDS_3D
  int z = (int)floor(pos.z * gridInverseCellSize) + (int)(gridDimZ / 2);
  y += gridDimY * z;
#endif
  return gridDimX * y + x;
}
