# GLSL ES for WebGL (experimental)

`OneShader.Glsl` compiles the vertex and fragment shaders of WebGL 1 and 2 pages (GLSL ES 1.00 and 3.00) and links them
to SPIR-V 1.5 for Vulkan 1.2. The API can change in any release; callers switch off diagnostic `OSHGLSL001` to use it.

```csharp
var options = new GlslOptions { WebGlVersion = 2 };
var vertex = GlslCompiler.Compile(vertexSource, ShaderStage.Vertex, options);
var fragment = GlslCompiler.Compile(fragmentSource, ShaderStage.Pixel, options);
var program = GlslProgram.Link(vertex, fragment);
```

Shader text is untrusted: bad input gives an info log, never an exception.

## What the host does

- **Coordinates.** The host's clip space has +y up (a Vulkan host uses a negative-height viewport). The vertex shader
  negates y and maps z from [-w, w] to [0, w], so row 0 of a render target is GL's bottom row. The host inverts the front
  face and turns the picture over when it shows it. `gl_PointCoord.y` is turned in the shader; `gl_FragCoord` and `dFdy`
  need nothing.
- **Bindings.** Everything is in descriptor set 0: binding 0 is the block of all uniforms outside uniform blocks, then one
  binding per uniform block, then a texture and a sampler binding per sampler element. All blocks are std140. The host
  writes the values listed in `Internals` (`gl_DepthRange`) into the default block.
- **Varyings.** A program links when the varyings its fragment shader reads fit by the packing rules of GLSL ES
  (1.00 Appendix A, 3.00 section 11) into `MaxVaryingVectors` rows; `gl_FragCoord`, `gl_FrontFacing` and `gl_PointCoord`
  count when read. In the SPIR-V each row is one location, so the locations stay below that limit. A row that holds a
  `centroid` value is sampled at the centroid.
- **Points.** `gl_PointSize` is always written, 1 when the shader says nothing.

## Safety

Every index is kept in range, every variable and output starts as zero, integer division by zero and `INT_MIN / -1` have
defined results, shift counts are masked and `texelFetch` stays inside the texture. Loops run as written; a host has to
watch for device timeouts.

## Limits

- Everything is computed in 32 bits; precision qualifiers are only checked.
- A variable outside uniform storage holds at most 4096 array elements.
- A sampler array indexed by a variable has at most 64 elements; structs with samplers cannot be passed to functions.
- Shadow lookups with a bias or explicit derivatives read the base level.
- Transform feedback names are checked and reported; nothing is captured yet.
- Only SPIR-V is produced.
