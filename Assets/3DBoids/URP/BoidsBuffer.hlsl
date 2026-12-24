#ifndef BoidsBuffer
#define BoidsBuffer

struct Boid {
    float3 pos;
    float3 vel;
};

StructuredBuffer<float3> meshPositions;
StructuredBuffer<float3> meshNormals;
StructuredBuffer<Boid> boids;
int vertCount;

void rotate3D(inout float3 v, float3 vel) {
    float pitch = atan2(vel.y, length(vel.xz)) - HALF_PI;
    v.yx = float2(v.y * cos(pitch) + v.x * sin(pitch), -v.y * sin(pitch) + v.x * cos(pitch));
    float yaw = atan2(vel.x, vel.z) - HALF_PI;
    v.xz = float2(v.x * cos(yaw) + v.z * sin(yaw), v.z * cos(yaw) - v.x * sin(yaw));
}

#ifdef _BIRDS
#include "../BirdShape.hlsl"

uint culled;
uint firstTriangle;
StructuredBuffer<TriangleSlots> triangles;

void BoidVert_float(uint vertexID, float _scale, out float3 v, out float3 n) {
#ifndef BATCHED_SHADOWS
    if (culled) {
        uint slot = firstTriangle + vertexID / 3;
        vertexID = triangles[slot / 6].ids[slot % 6] * 3 + vertexID % 3;
    }
#endif
    uint instanceID = vertexID / 9;
    uint corner = vertexID - instanceID * 9;
    Boid boid = boids[instanceID];
    BirdPose pose = GetBirdPose(boid.pos, boid.vel);
    v = BirdCorner(pose, corner) * _scale + boid.pos;

#ifdef BATCHED_SHADOWS
    float tilt = birdShape[corner].z * (corner < 6 ? pose.wingLift : -pose.wingLift);
#else
    float tilt = corner < 3 ? 0 : (corner < 6 ? pose.wingLift : -pose.wingLift);
#endif
    float3 normal = pose.up * sqrt(1 - tilt * tilt) - pose.side * tilt;
#if SHADERPASS == SHADERPASS_SHADOWCASTER
    float3 viewDir = UNITY_MATRIX_V[2].xyz;
#else
    float3 viewDir = _WorldSpaceCameraPos - v;
#endif
    n = dot(normal, viewDir) < 0 ? -normal : normal;
}
#else
void BoidVert_float(uint vertexID, float _scale, out float3 v, out float3 n) {
    uint instanceID = vertexID / vertCount;
    uint instanceVertexID = vertexID - instanceID * vertCount;
    Boid boid = boids[instanceID];
    float3 pos = meshPositions[instanceVertexID];
    float3 normal = meshNormals[instanceVertexID];
    rotate3D(pos, boid.vel);
    v = (pos * _scale) + boid.pos;
    rotate3D(normal, boid.vel);
#if SHADERPASS == SHADERPASS_SHADOWCASTER
    float3 viewDir = UNITY_MATRIX_V[2].xyz;
#else
    float3 viewDir = _WorldSpaceCameraPos - v;
#endif
    n = dot(normal, viewDir) < 0 ? -normal : normal;
}
#endif

void BoidNormal_float(float3 positionWS, out float3 n) {
    n = normalize(cross(ddx(positionWS), ddy(positionWS)));
    n = dot(n, _WorldSpaceCameraPos - positionWS) < 0 ? -n : n;
}
#endif
