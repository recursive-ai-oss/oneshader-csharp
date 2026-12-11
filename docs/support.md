# What OneShader supports

Vertex, pixel and compute shaders compile to optimized SPIR-V, Metal Shading
Language and WGSL, each with reflection. The build package
(`RecursiveAI.OneShader.Build`) embeds each selected target next to generated
C# bindings (the `OneShaderTargets` switch) and compiles shader variants; the
runtime API supports hot reload with a layout-compatibility check.

## Supported

- Wave intrinsics.
- 16-bit and 64-bit types.
- Specialization constants.
- Source-level debug information ([debugging shaders](debugging.md)).
- Bindless resources (SPIR-V and Metal).
- Cooperative matrices, including `bfloat16_t` (SPIR-V and Metal).
- Packed 8-bit dot products.

## Not supported

- Geometry, tessellation, mesh and ray-tracing stages.
- Bindless resources and cooperative matrices on WebGPU.
- The SM 6.5 partitioned wave operations (`WaveMatch`, `WaveMultiPrefix*`).
- Some features on some targets: the [SPIR-V](spirv-backend.md),
  [MSL](msl-backend.md) and [WGSL](wgsl-backend.md) backend pages list them.
  A feature a target cannot express is reported as a diagnostic naming the
  target.

The public API and the generated code follow
[Semantic Versioning](https://semver.org/); the
[changelog](../CHANGELOG.md) lists what each release changes.

## Known issues

- Signed `%` with a negative operand returns the unsigned remainder on NVIDIA
  drivers 595.99.02 and 620.73.04 (seen on an RTX 4070): `-5 % 3` gives 2, and
  `5 % -3` gives 5. This is a driver issue and affects SPIR-V from any
  compiler, DXC included. The SPIR-V OneShader emits is correct (`OpSRem`, as
  DXC emits), and other drivers (RADV, llvmpipe) return the truncating result.
