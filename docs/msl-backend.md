# The MSL backend

`MslBackend.Emit(IrModule, entryPointName, MslOptions?, DiagnosticBag)` writes one entry point, and everything it
reaches, as a single Metal Shading Language source file (language version 2.4 or newer; macOS 12 and iOS 15).
`Compile` with `CompileTarget.Msl` returns one UTF-8 text blob per entry point. Code is in `src/OneShader/Msl/`.
The same module and options always give the same text. Unsupported constructs are `OSH51xx` errors, never wrong code.

## Mapping decisions

- **Functions.** `vertex`, `fragment` and `kernel` functions. The entry function's name is the HLSL name, except
  reserved words (`main` becomes `main0`, `fragment` becomes `fragment0`): `MslBackend.EntryFunctionName`.
- **Push constants** are a `constant T& name [[buffer(n)]]` argument, where `n` is the next buffer index in declaration order
  like any constant buffer (recorded in reflection's `Msl` slot of the push block). The host fills it with `setVertexBytes`,
  `setFragmentBytes` or `setBytes`; the struct has the same byte layout as the SPIR-V block.
- **Module-scope variables** do not exist in MSL. Stage variables, `static` and `groupshared` variables become locals of
  the entry function; every helper that touches one (directly or through its callees) receives it as an extra reference
  parameter. Resources are entry-function arguments and are passed to helpers the same way.
- **Matrices.** HLSL `floatRxC` is MSL `floatRxC` (R columns of C components), so `m[i]` is row `i`, and `mul(a, b)` is
  `b * a`. Only float and half matrices exist in MSL, so integer and bool matrices are `array<intC, R>` (an array of rows) and `mul`,
  `transpose` and arithmetic on them are written out row by row. Matrices with one row or one column are scalars and vectors.
- **Buffers keep the byte layout of the SPIR-V target.** Every buffer struct is emitted with `packed_*` vectors, padded
  array elements and explicit `uchar padN[]` members so each member sits at its reflected offset; `bool` is a 32-bit
  `uint`. Matrices are stored as lines (columns when column-major) and converted when loaded or stored. Compile the
  output with `-DONESHADER_CHECK_LAYOUT` to turn on `static_assert`s of every struct size and member offset against the
  reflected layout.
- **Resource indices.** Buffers (constant, structured, byte-address), textures (including `Buffer<T>`) and samplers each
  count up from 0 in declaration order over the whole file, and an array of N resources takes N indices. All entry
  points of a file see the same indices; they are the `Msl` `TargetSlot` in reflection. Direct indices are used rather
  than argument buffers, because they need no encoder objects on the host and are trivially deterministic. Limits: 31
  buffers, 128 textures, 16 samplers per function (`OSH5105`). A vertex function with attributes reads them from buffer
  index `MslBackend.VertexBufferIndex` (30), one interleaved buffer using the reflected offsets and stride; resources
  may not use that index.
- **Stage I/O.** Vertex inputs are a `[[stage_in]]` struct with `[[attribute(n)]]`; vertex outputs and fragment inputs
  use `[[user(locnN)]]` with `[[flat]]`, `[[center_no_perspective]]`, `[[centroid_perspective]]`, `[[sample_perspective]]`;
  fragment outputs use `[[color(n)]]`, `[[depth(any)]]` (`[[depth(greater)]]` for `SV_DepthGreaterEqual`, `[[depth(less)]]` for `SV_DepthLessEqual`), `[[sample_mask]]`. `SV_VertexID`/`SV_InstanceID` are
  `[[vertex_id]]` and `[[instance_id]]`, which on Metal already include the draw's base vertex and base instance, as
  `VertexIndex`/`InstanceIndex` do in the SPIR-V target (`tools/metal-runner/probe-draw-ids.swift` shows it). Clip distances are
  `[[clip_distance]]`; `[[vk::builtin("PointSize")]]` (on a member, an `out` parameter or the entry function) becomes a float member with `[[point_size]]`. Clip-space Y points up in Metal and down in Vulkan: flip with the viewport, the shader does not.
- **Textures.** Textures used with comparison sampling become `depth*` types. Read-write textures get `read`, `write`
  or `read_write` access from their use. Array layers are split from the coordinate. Comparison samplers need their
  compare function set on the host sampler. Metal's 1D and 1D-array textures have no level-of-detail option on `sample`,
  so `SampleLevel` and `SampleBias` on them sample the base level and the level or bias argument is dropped (use a 2D texture of height 1 when other
  levels matter). `Load` with a constant texel offset adds the offset to the coordinate (the array layer is not offset).
  Typed buffers (`RWBuffer<T>`) are `texture_buffer`s: `RV[i] = v`, compound assignment, `RV[i].x = v` and `++` are a
  `read`/`write` pair, and every store to a `read_write` texture or typed buffer is followed by `fence()` so the thread
  reads its own write back (without it Metal may return the old texel); write-only ones have no fence. Atomics on them need Metal 3.1 like atomics on any texel (OSH5102 at 2.4).
- **Math.** `frac(x)` is `x - floor(x)` (Metal's `fract` clamps to just under 1, which turns an infinity into 0.99999994 where HLSL
  gives NaN). `tanh(x)` returns the sign of `x` once `|x|` passes 10 (5 for half), because Metal's `tanh` gives NaN for large positive
  arguments; NaN still gives NaN.
- **Control flow.** Rebuilt from the IR's merge/continue markers; short-circuit branches without markers use
  post-dominators. The loop's continue block is repeated before each `continue`.
- **Atomics** cast the address to `atomic_int`/`atomic_uint` with relaxed ordering. Compare-exchange loops over spurious failure.

- **Resource arrays** (`Texture2D T[4]`, `SamplerState S[2]`, arrays of structured, byte-address and constant buffers) are
  `array<texture2d<float>, 4>`, `array<sampler, 2>`, `array<device T*, N>` and `array<constant T*, N>` arguments; element
  `i` has Metal index `base + i`, which is what reflection reports as the slot of the array (its first index).
  `NonUniformResourceIndex(i)` is just `i`: Metal needs no hint.
- **Unbounded arrays and descriptor heaps** (`Texture2D T[]`, `ResourceDescriptorHeap`) are argument buffers, one buffer index each
  (counted with the other buffers in declaration order; reflection reports it as the slot). The parameter is
  `constant T_entry* T [[buffer(n)]]` where `T_entry` is a one-member struct holding the texture, sampler or buffer pointer (Metal accepts
  those types only as members of an argument-buffer struct), so descriptor `i` is `T[i].v`. The host fills a plain buffer of 8-byte descriptors
  with no argument encoder: element `i` is at byte offset `8 * i`, a texture's or sampler's `gpuResourceID` (`MTLResourceID`, sampler created with
  `supportArgumentBuffers = true`) or a buffer's `gpuAddress`; it calls `useResource`/`useResources` for everything the descriptors point to, then binds the
  buffer. This needs argument buffers tier 2 and macOS 13 / iOS 16 (Metal 3), although the shader text compiles at language version 2.4.
  `OneShader.Layouts` describes it (`MetalArgument.IsArgumentBuffer`, `DescriptorStride`, `ElementKinds`, `Encoding`). A heap read as several resource
  types is one argument buffer: the first type owns the parameter and the others are `reinterpret_cast` views of it. Evidence: the corpus cases
  `bindless_textures`, `bindless_buffers` and `bindless_heap` match the DXC/Vulkan outputs on an Apple M2 with Metal API and shader validation on. The
  alternative, `MTLArgumentEncoder` layouts, is device dependent and cannot be described as plain data.
- **Append and consume buffers** use the hidden counter buffer as a second buffer argument, like the SPIR-V target:
  `Append` adds one with an atomic and stores at the old value, `Consume` subtracts one and loads. `GetDimensions` on
  them is the same error as on any structured buffer.

## Packed dot products

Metal has no packed 8-bit dot instruction and `dot` is for floating point, so `dot4add_i8packed` / `dot4add_u8packed` widen the lanes (`int4(as_type<char4>(a))`, `uint4(as_type<uchar4>(a))`), multiply, sum the four products and add the accumulator in `uint` so it wraps.

## Wave and quad intrinsics

SIMD-group and quad-group functions (Metal 2.1 and later): `simd_sum`, `simd_product`, `simd_min`/`max`, `simd_and`/`or`/`xor`, `simd_prefix_exclusive_sum`/`product`, `simd_any`/`all`, `simd_ballot` (the 64-bit vote is split into the `uint4` HLSL returns), `simd_is_first`, `simd_shuffle` (`WaveReadLaneAt`), `simd_broadcast_first`, `quad_shuffle_xor` (`QuadReadAcross*`) and `quad_shuffle` (`QuadReadLaneAt`). `WaveGetLaneIndex` and `WaveGetLaneCount` read the `[[thread_index_in_simdgroup]]` and `[[threads_per_simdgroup]]` entry arguments once; helper functions get them as lifted parameters. `WaveActiveAllEqual` compares with `simd_broadcast_first`; the count-bits functions sum or scan `uint(condition)`.

## Specialization constants

A constant is declared at file scope as `constant T Name [[function_constant(N)]];` (N is the HLSL `constant_id`, MSL 2.4 section 5.8.1) and read through
`constant T Name_value = is_function_constant_defined(Name) ? Name : default;`, so a host that sets nothing gets the HLSL default. A function that declares
function constants cannot build a pipeline state as it is, even when every default is wanted: create it with
`makeFunction(name:constantValues:)`, using an empty `MTLFunctionConstantValues` for the defaults. `SpecializationValues.ToMetal()` gives index, `MTLDataType`
number (float 3, int 29, uint 33, bool 53) and the 32-bit pattern for `setConstantValue(_:type:index:)`; a Metal bool is one byte. Only the constants an
entry point reads are declared.

## 16-bit and 64-bit types

`half`, `short`, `ushort`, `long` and `ulong` are the native MSL types (with `Enable16BitTypes`; without it `half` and min-precision are 32-bit).
The only 64-bit atomics are `atomic_max_explicit` and `atomic_min_explicit` on an `atomic_ulong` in device memory, returning void (MSL
spec 6.16.4.6, Apple silicon); the backend emits exactly that for unsigned `InterlockedMax`/`InterlockedMin` (and `InterlockedMax64`/`InterlockedMin64` on a `RWByteAddressBuffer`) on a buffer whose result is unused. Any other 64-bit
atomic, any use of `double`, and 64-bit integer vectors in buffers (no packed long vectors) are errors (OSH5102) at the line of the first use. Min-precision
`RelaxedPrecision` has no MSL equivalent: values are computed in 32 bits.

## Cooperative matrices and bfloat16

A cooperative matrix is a struct of `simdgroup_matrix<T, 8, 8>` tiles (named `CoopMatrix_<element>_<rows>x<cols>_<A|B|Acc>`), so rows and columns must be multiples of
8 (anything else is OSH5102 at the declaration). `Load`/`Store` are one `simdgroup_load`/`simdgroup_store` per tile from a device buffer or a `threadgroup`
array at the tile's element offset with the runtime stride; column-major swaps the tile origin and passes the transpose flag. `MulAdd` is a
`simdgroup_multiply_accumulate` per K step, `Zero()` is `make_filled_simdgroup_matrix`, `m[i]` is `thread_elements()` of the tiles in order, and `Length()` is
2 per tile. The element order of `m[i]` differs from SPIR-V's. One simdgroup owns a 16x16 matrix as 2x2 tiles; every call must be reached by the whole simdgroup
(a 32-thread group on Apple GPUs).

`bfloat16_t` is `bfloat`; the file header then says Metal 3.1 (macOS 14, iOS 17), and a host compiling it must set the language version to 3.1
(`MTLLanguageVersion.version3_1`, or `-std=metal3.1` for the command line compiler). The corpus cases `coop_f16`, `coop_bf16` and `coop_layouts` run on an Apple M2
bit-exact against the CPU result (`tools/run-metal-parity.sh`; the runner takes the language version from the manifest's `language` line).

### Threadgroup memory

The MSL declares exactly the HLSL's `groupshared` variables as `threadgroup` variables, once each, in the kernel; cooperative-matrix loads and
stores read and write them in place (`simdgroup_load`/`simdgroup_store` on a pointer into the array), with no staging copy and no scratch. On an
Apple M2 `staticThreadgroupMemoryLength` equals the declared bytes: `coop_gemm_f32` (eight simdgroups, two 64x64 `float` tiles, 32768 bytes declared)
reports 32768, `coop_f16` 1024, `coop_layouts` 1280. Two things make a host's number differ from the HLSL's:

- **Shader validation doubles it.** With `MTL_SHADER_VALIDATION=1` (Xcode's scheme option, and the corpus runner's default) Metal instruments the
  kernel and reports twice the bytes (65536 for `coop_gemm_f32`), which fails pipeline use above 16 KB of declared memory. Measure budgets with
  shader validation off; `tools/run-metal-parity.sh run` reruns a case without it when the instrumented figure exceeds the limit and prints
  each kernel's reported bytes.
- **Three-component vectors are 16 bytes in MSL.** An HLSL `float3` element costs 12 bytes in the HLSL's own packing but 16 in a `threadgroup`
  `float3` (and `float3x3` 48 instead of 36). Use `float4`, or three scalars, in a tile that has to
  stay under the limit. `bool` elements shrink to one byte.

## Debug information

With `CompileOptions.DebugInfo` set to `Lines` or `Full` the source has `#line N "file"` directives (file names as in [debugging.md](debugging.md)) before the first
statement that comes from each HLSL line, before every function, and after every block the emitter writes out of order, so the position never carries over
from unrelated code. Directives are always at the start of a line and never inside an expression. Metal's compiler turns them into the line table:
`metal -gline-tables-only -frecord-sources` records the file names (`!DIFile(filename: "sprite.hlsl")`) and HLSL line numbers in the metallib, which Xcode's
shader debugger uses. Errors the Metal compiler reports for the generated code then point at HLSL lines; compile without debug information to see them in the MSL text.
Without the option the text has no directives.

## Not supported (errors)

`double` (Metal has no 64-bit float); `SV_CullDistance`; `GetDimensions` on structured buffers (`ArrayLength`: Metal cannot
query it); atomics on textures (Metal 3.1); `WaveMatch` and `WaveMultiPrefix*` (front-end error); the lane index and count in vertex shaders (Metal has no SIMD-group attribute for them); 64-bit integer vectors in
buffers; jumps out of several nested loops at once; comparison sampling on 1D/3D textures; texel offsets on cube/1D textures; overlapping `packoffset` members.

Known deviations: `discard` in a helper that was not inlined calls `discard_fragment()` and returns, so the caller keeps running with writes suppressed; memory-only barriers are emitted as full threadgroup barriers (MSL 2.4 has no fence); signed integer
overflow is undefined in MSL where HLSL wraps; Metal enables fast-math by default, so NaN and infinity handling is not
guaranteed unless the host disables fast math.

`precise` is honoured whatever the host's math mode. A function with precise arithmetic starts with
`#pragma clang fp reassociate(off)` and `#pragma clang fp contract(off)` (no fused multiply-add, no reordered sums; measured with
`xcrun metal`: fast math sets `fast` on every operation, these two pragmas remove `reassoc` and `contract`), and a precise division is
`precise::divide`, because there is no pragma that stops `a / b` becoming `a * (1 / b)`. The flags `nnan`, `ninf`, `nsz`, `arcp` and
`afn` stay set under fast math. `tools/run-metal-parity.sh run` with `ONESHADER_METAL_MATH=fast` and `safe` both match DXC on
`lang_precise_math`; without the pragmas the fast run differs in 11 bytes.

A `switch` whose cases fall through is written as a C++ `switch` with the same fall-through; values of the case's phis that arrive
from the switch are assigned before it, and a `break` or `continue` inside a nested `if` in a case is written out.

## Checking

`tools/validate-msl.sh <dir>` compiles every `.metal` file in a directory with `xcrun -sdk macosx metal -c` (layout
asserts on) and packs it with `metallib`. Produce the files with
`ONESHADER_MSL_OUT=<dir> dotnet test tests/OneShader.Tests --filter-method '*MslBackendTests*'` (optimized files in
`<dir>`, unoptimized in `<dir>/O0`).

## Running on a Metal GPU

`tools/run-metal-parity.sh` runs every corpus case as MSL on a Metal device and compares it with DXC's SPIR-V on Vulkan.
Three steps share one exchange directory: `export` (a machine with Vulkan and DXC) writes the MSL, the inputs and the
reference outputs; `run` (a Mac with Xcode, no .NET needed) builds `tools/metal-runner` and executes each case with Metal API
and shader validation on, so a validation message fails the case; `compare` prints the per-case table. Allowed differences
are in `corpus/metal-tolerances.txt`; everything else must match as the Vulkan parity suite requires.

The runner draws with a viewport of negative height. Clip-space Y points up in Metal and down in Vulkan, and the corpus
shaders are written for Vulkan; the flipped viewport puts the same vertex positions on the same pixels (including
`SV_Position`). The mirrored viewport reverses the winding Metal sees, so Vulkan's counter-clockwise front face is also
counter-clockwise on Metal (back-face culling on `pbr_forward` shows it). Depth range and the
texture origin already agree. Vertex buffer binding N is Metal buffer 30 - N, described to Metal with a vertex descriptor.
