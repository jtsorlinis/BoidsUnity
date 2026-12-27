#ifndef BoidsBuffer
#define BoidsBuffer

#include "../BirdShape.hlsl"

struct Boid {
    float3 pos;
    float3 vel;
};

StructuredBuffer<Boid> boids;
StructuredBuffer<TriangleSlots> triangles;
uint culled;
uint firstTriangle;

void BoidVert_float(uint vertexID, float _scale, out float3 v, out float3 n) {
    if (culled) {
        uint slot = firstTriangle + vertexID / 3;
        vertexID = triangles[slot / 6].ids[slot % 6] * 3 + vertexID % 3;
    }
    uint instanceID = vertexID / 9;
    uint corner = vertexID - instanceID * 9;
    Boid boid = boids[instanceID];
    BirdPose pose = GetBirdPose(boid.pos, boid.vel);
    v = BirdCorner(pose, corner) * _scale + boid.pos;

    float3 normal = BirdNormal(pose, corner);
#if SHADERPASS == SHADERPASS_SHADOWCASTER
    float3 viewDir = UNITY_MATRIX_V[2].xyz;
#else
    float3 viewDir = _WorldSpaceCameraPos - v;
#endif
    n = dot(normal, viewDir) < 0 ? -normal : normal;
}

void BoidNormal_float(float3 positionWS, out float3 n) {
    n = normalize(cross(ddx(positionWS), ddy(positionWS)));
    n = dot(n, _WorldSpaceCameraPos - positionWS) < 0 ? -n : n;
}
#endif
