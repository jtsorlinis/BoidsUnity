#ifndef BirdShape
#define BirdShape

static const float3 birdShape[9] = {
  float3(0, 0, 0), float3(1, 0.14, 0), float3(1, -0.14, 0),
  float3(0.2, 0, 0), float3(0.55, 0, 0), float3(0.62, 0.7, 1),
  float3(0.2, 0, 0), float3(0.55, 0, 0), float3(0.62, -0.7, 1),
};
static const float3x3 waveAxes = float3x3(2, 3, 6, 3, -6, 2, 6, 2, -3) / 7;
static const float waveNumber = 16;
static const float wingSwing = 0.7;
static const float wingRest = 0.15;
static const float wingGlide = 0.3;
static const float glideSlope = 0.4;
static const float climbSwing = 0.15;
static const float tuckBack = 0.3;
static const float tuckIn = 0.55;

struct BirdPose {
  float3 forward;
  float3 side;
  float3 up;
  float tuck;
  float wingLift;
};

BirdPose GetBirdPose(float3 pos, float3 vel) {
  BirdPose pose;
  float3 forward = normalize(vel);
  float3 level = float3(forward.z, 0, -forward.x);
  pose.forward = forward;
  pose.side = level * rsqrt(max(dot(level, level), 1e-12));
  pose.up = cross(forward, pose.side);
  pose.tuck = smoothstep(glideSlope, 1, -forward.y);

  float3 heading = mul(waveAxes, forward);
  float beat = dot(heading * heading, sin(mul(waveAxes, pos) * waveNumber));

  float steep = clamp(forward.y / glideSlope, -1, 1);
  float effort = 1 + steep * (steep < 0 ? 1 : climbSwing);
  float rest = lerp(wingGlide, wingRest, min(effort, 1));
  pose.wingLift = beat * wingSwing * effort + rest;
  return pose;
}

float3 BirdCorner(BirdPose pose, uint corner) {
  float3 shape = birdShape[corner];
  float tuck = pose.tuck * shape.z;
  float back = shape.x + tuck * tuckBack;
  float outward = shape.y * (1 - tuck * tuckIn);
  float lift = pose.wingLift * shape.z;
  float reach = sqrt(1 - lift * lift);
  return pose.forward * (0.5 - back) + pose.side * (outward * reach) + pose.up * (abs(outward) * lift);
}

float3 BirdNormal(BirdPose pose, uint corner) {
  float tilt = birdShape[corner].z * (corner < 6 ? pose.wingLift : -pose.wingLift);
  return pose.up * sqrt(1 - tilt * tilt) - pose.side * tilt;
}

struct TriangleSlots {
  uint ids[6];
};
#endif
