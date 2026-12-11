# Performance

OneShader compiles a shader about 2.3 times faster than DXC when both run as native processes, and about 16 times slower when it runs as an ordinary .NET process that has to start the runtime and JIT-compile the compiler first. Both are measured below, on the same 110 entry points, with the compiler's SPIR-V compared against DXC's SPIR-V. This page prints all of it: the tables, the losses and the method.

Every number comes from the files in [`bench/results/`](../bench/results), measured on version 1.7.3 (commit 8532e6e, 2026-12-11) on one workstation (see [Method](#method)). Treat them as local measurements, not promises for your hardware.

## Results at a glance

One shader compile per process, for each of the 110 (file, entry point) pairs the repository's execution-parity cases compile that DXC also compiles (29 2D-renderer, 26 3D, 24 compute, 19 language-feature and 12 type entry points; the two DXC refuses are listed under [Method](#method)). DXC is the released binary run with `-spirv`; its default optimization. OneShader is a small command-line wrapper around `ShaderCompiler.CompileFile`, built three ways: as a NativeAOT binary, as a framework-dependent ReadyToRun build, and as a plain framework-dependent (JIT) build. Time is wall-clock from creating the process to its exit, with the blob written to disk. The ratio is DXC's time divided by ours per entry point, summarized by the geometric mean; a time within 5% of DXC's is a tie.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/recursive-ai-oss/oneshader-csharp/main/docs/img/oneshader-hero-dark.svg">
  <img alt="Bar chart: how many times faster or slower OneShader's compile is than DXC's, per task, log scale. NativeAOT is about 2.3 times faster, warm and cold. ReadyToRun is about 6 times slower and the JIT build 15 to 16 times slower." src="https://raw.githubusercontent.com/recursive-ai-oss/oneshader-csharp/main/docs/img/oneshader-hero-light.svg">
</picture>

The chart is drawn from the results file by [`bench/make-report.py`](../bench/make-report.py).

<!-- begin:summary -->
| Task (one process per entry point) | Entry points | Time vs DXC (geometric mean) | Fastest | Slowest | Entry points slower than DXC |
|---|--:|---|---|---|--:|
| NativeAOT, warm: 2D renderer | 29 | 2.37× faster | 2.79× faster | 2.05× faster | 0 |
| NativeAOT, warm: 3D (PBR set) | 26 | 2.31× faster | 2.86× faster | 2.09× faster | 0 |
| NativeAOT, warm: compute | 24 | 2.32× faster | 2.71× faster | 2.05× faster | 0 |
| NativeAOT, warm: language features | 19 | 2.32× faster | 2.81× faster | 1.87× faster | 0 |
| NativeAOT, warm: types | 12 | 2.36× faster | 2.62× faster | 2.05× faster | 0 |
| NativeAOT, warm: all | 110 | 2.33× faster | 2.86× faster | 1.87× faster | 0 |
| NativeAOT, cold: all | 110 | 2.34× faster | 3.55× faster | 1.39× faster | 0 |
| ReadyToRun, warm: all | 110 | 6.11× slower | 2.82× slower | 7.70× slower | 110 |
| ReadyToRun, cold: all | 110 | 5.98× slower | 2.63× slower | 8.98× slower | 110 |
| JIT, warm: all | 110 | 15.6× slower | 7.21× slower | 18.9× slower | 110 |
| JIT, cold: all | 110 | 15.2× slower | 6.47× slower | 21.0× slower | 110 |
<!-- end:summary -->

"Warm" is the median of 10 repeated runs per entry point; "cold" is the first run of each entry point right after the corpus was written to a fresh directory.

### The losses

- **Started as a .NET process, OneShader is slower than DXC on every entry point.** The JIT build is 15.6× slower warm (146 ms median per entry point against DXC's 8.9 ms) and 15.2× slower cold; ReadyToRun is 6.1× and 6.0× slower (57 ms median). Almost all of that is starting the runtime and compiling or loading the compiler's code, not compiling the shader: the same compile inside a running process takes 0.38 ms at the median ([in-process](#in-process-compile-time)). The NativeAOT build is the one that wins, so a command-line tool that compiles shaders should ship NativeAOT; the MSBuild task runs inside the build's own long-lived .NET process, where the runtime start-up is paid once per build, not once per shader (that case, the first compile in a fresh process, is not measured here).
- **The SPIR-V is larger than DXC's with debug names on, which is the default.** 98 of 110 entry points are larger, 84,331 words against DXC's 76,283 (+10.6%); the worst are `lang/sizeof_static.hlsl:CSMain` (+90%), `types/byte_address_aggregates.hlsl:CSMain` (+68%) and `3d/skinned.hlsl:VSMain` (+60%). With names off (`CompileOptions.KeepNames = false`) the total is 73,859 words, 3.2% below DXC, with 90 entry points smaller. DXC emits no names unless asked, so the second comparison is the like-for-like one; the first is what the compiler gives you by default ([table](#output-size)).
- **The optimizer is the largest cost of a compile.** With it off, SPIR-V takes 0.16 ms at the median instead of 0.38 ms (2.4× less); the worst file, `3d/bloom_downsample.hlsl`, takes 1.53 ms with the optimizer and 0.29 ms without (5.3×). That is the price of the smaller output; see the in-process table.
- **MSL and WGSL are not on the chart.** DXC has no such outputs, so there is nothing to compare; their in-process times are in the table. They also refuse some corpus shaders, which are left out of those columns: MSL refuses 4 files (append/consume buffers and some 64-bit features), WGSL 13 (also bindless resources, 16-bit and 64-bit types, and `3d/stage_io.hlsl`); the list and the diagnostics are in [`bench/results/inproc/`](../bench/results/inproc).
- **No in-process comparison with DXC.** DXC is timed as a process only. Its in-process cost is not measured, so the in-process numbers below stand alone.

## In-process compile time

`ShaderCompiler.Compile` called on the source text in a warm process, every entry point of a file in one call, SPIR-V with the default optimizer unless the column says otherwise. BenchmarkDotNet 0.15.8 with the memory diagnoser, in-process toolchain, 3 warm-up and 12 measured iterations of at least 150 ms each (10 to 12 kept after outlier removal); the mean in milliseconds, then the standard deviation in brackets, and the managed allocation per call in KiB. Includes (`3d/brdf.hlsli`) are read from disk during the compile; the shader text is read once beforehand.

Over the 81 files: the median file compiles in 0.38 ms and allocates 0.77 MiB; the slowest is `lang/loop_exits.hlsl` at 2.6 ms and 5.0 MiB. MSL costs about 14% more than SPIR-V at the median and WGSL about 9% more. The first row, `2d/blit.hlsl` with SPIR-V, was the first benchmark the process ran and shows it (a standard deviation of 31% of its mean; the same file with MSL, run later, takes 0.17 ms): read that one cell as a warm-up artifact.

<!-- begin:inproc -->
| File | SPIR-V ms | alloc KiB | SPIR-V, optimizer off ms | alloc KiB | MSL ms | alloc KiB | WGSL ms | alloc KiB |
|---|--:|--:|--:|--:|--:|--:|--:|--:|
| `2d/blit.hlsl` | 0.368 (±0.113) | 354 | 0.082 (±0.002) | 213 | 0.167 (±0.008) | 370 | 0.178 (±0.006) | 376 |
| `2d/blur.hlsl` | 0.372 (±0.019) | 713 | 0.153 (±0.002) | 369 | 0.361 (±0.009) | 743 | 0.370 (±0.007) | 756 |
| `2d/color_grade.hlsl` | 0.374 (±0.024) | 755 | 0.162 (±0.003) | 406 | 0.378 (±0.017) | 787 | 0.383 (±0.010) | 814 |
| `2d/msdf_text.hlsl` | 0.401 (±0.008) | 852 | 0.180 (±0.002) | 456 | 0.423 (±0.009) | 901 | 0.495 (±0.038) | 922 |
| `2d/quad_ops.hlsl` | 0.298 (±0.005) | 638 | 0.124 (±0.001) | 308 | 0.314 (±0.006) | 665 | 0.313 (±0.009) | 685 |
| `2d/renderer/quad.hlsl` | 0.831 (±0.016) | 1761 | 0.362 (±0.005) | 913 | 0.880 (±0.032) | 1841 | 0.852 (±0.011) | 1890 |
| `2d/renderer/tile.hlsl` | 0.678 (±0.012) | 1485 | 0.304 (±0.002) | 789 | 0.723 (±0.009) | 1552 | 0.733 (±0.013) | 1590 |
| `2d/renderer/ui.hlsl` | 2.541 (±0.092) | 4382 | 0.972 (±0.016) | 1764 | 2.713 (±0.079) | 4674 | 2.484 (±0.032) | 4781 |
| `2d/sdf_text.hlsl` | 0.316 (±0.005) | 708 | 0.149 (±0.001) | 392 | 0.356 (±0.011) | 751 | 0.333 (±0.007) | 771 |
| `2d/spec_const_pixel.hlsl` | 0.251 (±0.016) | 495 | 0.106 (±0.002) | 264 | 0.279 (±0.013) | 531 | 0.240 (±0.002) | 536 |
| `2d/sprite.hlsl` | 0.208 (±0.005) | 467 | 0.110 (±0.003) | 270 | 0.263 (±0.015) | 499 | 0.225 (±0.003) | 523 |
| `2d/tilemap.hlsl` | 0.347 (±0.010) | 723 | 0.160 (±0.005) | 399 | 0.395 (±0.016) | 761 | 0.360 (±0.003) | 784 |
| `2d/ui_rect.hlsl` | 0.898 (±0.041) | 1756 | 0.338 (±0.014) | 825 | 0.921 (±0.022) | 1862 | 0.889 (±0.021) | 1957 |
| `3d/bloom_downsample.hlsl` | 1.529 (±0.051) | 3042 | 0.288 (±0.002) | 782 | 1.566 (±0.057) | 3187 | 1.606 (±0.049) | 3234 |
| `3d/bloom_upsample.hlsl` | 0.445 (±0.018) | 896 | 0.177 (±0.002) | 472 | 0.470 (±0.012) | 939 | 0.496 (±0.016) | 966 |
| `3d/clustered_lights.hlsl` | 1.288 (±0.054) | 2415 | 0.477 (±0.003) | 1116 | 1.351 (±0.042) | 2538 | 1.407 (±0.035) | 2559 |
| `3d/ibl.hlsl` | 0.794 (±0.013) | 1726 | 0.429 (±0.012) | 1077 | 0.877 (±0.034) | 1853 | 0.895 (±0.015) | 1822 |
| `3d/pbr_forward.hlsl` | 1.925 (±0.096) | 3234 | 0.726 (±0.013) | 1459 | 1.771 (±0.039) | 3418 | 1.918 (±0.110) | 3451 |
| `3d/push_lit.hlsl` | 0.377 (±0.008) | 792 | 0.168 (±0.002) | 426 | 0.390 (±0.009) | 851 | 0.421 (±0.009) | 866 |
| `3d/shadow_cascades.hlsl` | 1.377 (±0.056) | 2683 | 0.489 (±0.006) | 1106 | 1.741 (±0.100) | 2839 | 1.557 (±0.045) | 2869 |
| `3d/shadow_depth.hlsl` | 0.132 (±0.002) | 266 | 0.067 (±0.000) | 155 | 0.170 (±0.008) | 285 | 0.157 (±0.005) | 311 |
| `3d/skinned.hlsl` | 0.417 (±0.013) | 917 | 0.185 (±0.002) | 481 | 0.518 (±0.034) | 971 | 0.513 (±0.015) | 1111 |
| `3d/ssao.hlsl` | 0.636 (±0.014) | 1336 | 0.264 (±0.008) | 681 | 0.798 (±0.046) | 1400 | 0.734 (±0.016) | 1443 |
| `3d/stage_io.hlsl` | 0.470 (±0.011) | 994 | 0.209 (±0.006) | 515 | 0.530 (±0.018) | 1034 | refused | – |
| `3d/tonemap.hlsl` | 0.600 (±0.014) | 1172 | 0.251 (±0.001) | 581 | 0.658 (±0.018) | 1212 | 0.681 (±0.018) | 1223 |
| `compute/append_consume.hlsl` | 0.210 (±0.010) | 438 | 0.099 (±0.001) | 246 | refused | – | refused | – |
| `compute/atomics_signed.hlsl` | 0.567 (±0.009) | 1315 | 0.262 (±0.008) | 738 | 0.623 (±0.024) | 1379 | 0.681 (±0.013) | 1447 |
| `compute/cluster_build.hlsl` | 0.535 (±0.017) | 1146 | 0.169 (±0.001) | 436 | 0.582 (±0.012) | 1189 | 0.618 (±0.015) | 1244 |
| `compute/cull_instances.hlsl` | 0.441 (±0.013) | 875 | 0.162 (±0.001) | 394 | 0.480 (±0.011) | 910 | 0.502 (±0.014) | 910 |
| `compute/depth_bounds.hlsl` | 0.282 (±0.008) | 590 | 0.127 (±0.002) | 330 | 0.292 (±0.003) | 620 | 0.307 (±0.009) | 628 |
| `compute/dot4_packed.hlsl` | 0.136 (±0.002) | 333 | 0.071 (±0.001) | 213 | 0.147 (±0.005) | 337 | 0.153 (±0.005) | 340 |
| `compute/float_extremes.hlsl` | 0.207 (±0.008) | 499 | 0.095 (±0.001) | 307 | 0.230 (±0.010) | 490 | 0.226 (±0.006) | 504 |
| `compute/frac_tanh_edges.hlsl` | 0.083 (±0.001) | 201 | 0.043 (±0.001) | 126 | 0.090 (±0.002) | 202 | 0.096 (±0.003) | 205 |
| `compute/group_return_barrier.hlsl` | 0.159 (±0.003) | 338 | 0.072 (±0.002) | 189 | 0.166 (±0.006) | 347 | 0.170 (±0.004) | 348 |
| `compute/histogram.hlsl` | 0.208 (±0.008) | 427 | 0.097 (±0.001) | 243 | 0.214 (±0.007) | 443 | 0.221 (±0.005) | 441 |
| `compute/ibl_prefilter.hlsl` | 0.842 (±0.018) | 1682 | 0.313 (±0.007) | 788 | 1.016 (±0.030) | 1763 | 0.898 (±0.015) | 1784 |
| `compute/image_filter.hlsl` | 0.428 (±0.012) | 849 | 0.176 (±0.002) | 427 | 0.489 (±0.019) | 866 | 0.458 (±0.015) | 902 |
| `compute/light_cull.hlsl` | 0.356 (±0.007) | 728 | 0.152 (±0.004) | 382 | 0.418 (±0.023) | 759 | 0.374 (±0.009) | 768 |
| `compute/load_offset.hlsl` | 0.127 (±0.002) | 288 | 0.066 (±0.001) | 183 | 0.145 (±0.005) | 291 | 0.152 (±0.012) | 305 |
| `compute/particles.hlsl` | 0.395 (±0.010) | 767 | 0.151 (±0.001) | 391 | 0.475 (±0.019) | 822 | 0.449 (±0.019) | 856 |
| `compute/prefix_sum.hlsl` | 0.209 (±0.003) | 460 | 0.101 (±0.003) | 239 | 0.258 (±0.010) | 467 | 0.255 (±0.012) | 483 |
| `compute/push_kernel.hlsl` | 0.193 (±0.003) | 435 | 0.088 (±0.003) | 223 | 0.253 (±0.010) | 449 | 0.235 (±0.006) | 458 |
| `compute/rem_negative.hlsl` | 0.258 (±0.007) | 627 | 0.123 (±0.002) | 355 | 0.307 (±0.012) | 636 | 0.320 (±0.035) | 656 |
| `compute/resource_select.hlsl` | 0.533 (±0.012) | 1064 | 0.207 (±0.002) | 473 | 0.662 (±0.024) | 1116 | 0.611 (±0.024) | 1133 |
| `compute/shared_rw_entries.hlsl` | 0.084 (±0.001) | 215 | 0.052 (±0.001) | 160 | 0.096 (±0.005) | 215 | 0.090 (±0.004) | 216 |
| `compute/spec_const_compute.hlsl` | 0.211 (±0.004) | 446 | 0.102 (±0.002) | 238 | 0.275 (±0.011) | 473 | 0.237 (±0.011) | 470 |
| `compute/stage_layouts.hlsl` | 0.267 (±0.012) | 612 | 0.141 (±0.002) | 362 | 0.322 (±0.008) | 624 | 0.282 (±0.007) | 651 |
| `compute/wave_ballot.hlsl` | 0.501 (±0.005) | 1203 | 0.229 (±0.004) | 630 | 0.636 (±0.020) | 1252 | 0.545 (±0.012) | 1289 |
| `compute/wave_reduce.hlsl` | 0.800 (±0.020) | 1752 | 0.373 (±0.011) | 868 | 0.988 (±0.047) | 1810 | 0.857 (±0.022) | 1847 |
| `compute/wave_scan_compact.hlsl` | 0.384 (±0.014) | 810 | 0.162 (±0.004) | 412 | 0.465 (±0.016) | 829 | 0.399 (±0.016) | 853 |
| `lang/bindless_buffers.hlsl` | 0.282 (±0.031) | 573 | 0.137 (±0.006) | 340 | 0.294 (±0.008) | 586 | refused | – |
| `lang/bindless_heap.hlsl` | 0.276 (±0.012) | 605 | 0.151 (±0.006) | 358 | 0.338 (±0.012) | 625 | refused | – |
| `lang/bindless_textures.hlsl` | 0.290 (±0.003) | 666 | 0.147 (±0.002) | 373 | 0.358 (±0.020) | 686 | refused | – |
| `lang/bit_fields.hlsl` | 0.417 (±0.026) | 913 | 0.172 (±0.006) | 447 | 0.478 (±0.020) | 938 | 0.443 (±0.023) | 967 |
| `lang/continue_unrolled.hlsl` | 0.281 (±0.052) | 324 | 0.057 (±0.001) | 144 | 0.187 (±0.004) | 333 | 0.175 (±0.003) | 333 |
| `lang/declaration_forms.hlsl` | 0.593 (±0.132) | 1037 | 0.208 (±0.009) | 474 | 0.591 (±0.024) | 1039 | 0.541 (±0.017) | 1062 |
| `lang/inheritance.hlsl` | 0.439 (±0.007) | 980 | 0.190 (±0.005) | 454 | 0.551 (±0.013) | 997 | 0.492 (±0.019) | 1004 |
| `lang/loop_exits.hlsl` | 2.616 (±0.057) | 5142 | 0.838 (±0.029) | 1653 | 3.449 (±0.197) | 5353 | 2.905 (±0.116) | 5473 |
| `lang/members.hlsl` | 0.487 (±0.012) | 1090 | 0.197 (±0.005) | 445 | 0.592 (±0.021) | 1103 | 0.525 (±0.015) | 1125 |
| `lang/operators.hlsl` | 0.793 (±0.005) | 1966 | 0.338 (±0.011) | 840 | 0.962 (±0.026) | 1964 | 0.862 (±0.028) | 1974 |
| `lang/precise_math.hlsl` | 0.234 (±0.006) | 518 | 0.114 (±0.003) | 279 | 0.292 (±0.010) | 519 | 0.253 (±0.006) | 532 |
| `lang/resource_arrays.hlsl` | 0.330 (±0.005) | 725 | 0.176 (±0.002) | 421 | 0.415 (±0.020) | 737 | refused | – |
| `lang/resource_locals.hlsl` | 0.344 (±0.005) | 792 | 0.158 (±0.008) | 380 | 0.424 (±0.011) | 799 | 0.395 (±0.012) | 827 |
| `lang/sizeof_static.hlsl` | 0.278 (±0.003) | 677 | 0.124 (±0.002) | 321 | 0.362 (±0.016) | 683 | 0.324 (±0.012) | 710 |
| `lang/statics_and_literals.hlsl` | 0.525 (±0.008) | 1237 | 0.320 (±0.018) | 766 | 0.661 (±0.015) | 1257 | 0.586 (±0.029) | 1262 |
| `lang/switch_flow.hlsl` | 0.481 (±0.015) | 1034 | 0.160 (±0.003) | 398 | 0.630 (±0.023) | 1074 | 0.525 (±0.011) | 1119 |
| `lang/tbuffer.hlsl` | 0.191 (±0.007) | 411 | 0.099 (±0.004) | 231 | 0.243 (±0.011) | 435 | 0.223 (±0.008) | 457 |
| `lang/templates.hlsl` | 0.755 (±0.014) | 1582 | 0.359 (±0.015) | 818 | 0.867 (±0.042) | 1587 | 0.810 (±0.033) | 1622 |
| `types/byte_address_aggregates.hlsl` | 0.664 (±0.015) | 1360 | 0.216 (±0.009) | 560 | 0.759 (±0.033) | 1390 | 0.692 (±0.026) | 1475 |
| `types/byte_address_atomic64.hlsl` | 0.246 (±0.007) | 576 | 0.131 (±0.002) | 347 | refused | – | refused | – |
| `types/byte_address_atomic64_minmax.hlsl` | 0.094 (±0.002) | 222 | 0.050 (±0.002) | 132 | 0.111 (±0.004) | 222 | refused | – |
| `types/byte_address_struct.hlsl` | 0.213 (±0.004) | 480 | 0.106 (±0.001) | 265 | 0.258 (±0.010) | 479 | 0.250 (±0.011) | 491 |
| `types/byte_address_wide.hlsl` | 0.186 (±0.004) | 431 | 0.101 (±0.004) | 250 | 0.240 (±0.018) | 436 | refused | – |
| `types/double_math.hlsl` | 0.553 (±0.006) | 1309 | 0.262 (±0.006) | 702 | refused | – | refused | – |
| `types/half_math.hlsl[ONESHADER_16BIT=1]` | 0.465 (±0.013) | 1068 | 0.242 (±0.010) | 626 | 0.558 (±0.030) | 1109 | 0.517 (±0.012) | 1229 |
| `types/int16.hlsl[ONESHADER_16BIT=1]` | 0.531 (±0.012) | 1260 | 0.252 (±0.003) | 692 | 0.633 (±0.017) | 1294 | refused | – |
| `types/int64.hlsl` | 0.801 (±0.023) | 1689 | 0.396 (±0.009) | 912 | refused | – | refused | – |
| `types/int64_atomic.hlsl` | 0.126 (±0.001) | 308 | 0.071 (±0.001) | 197 | 0.152 (±0.008) | 310 | refused | – |
| `types/matrices_int_bool.hlsl` | 0.482 (±0.011) | 1118 | 0.231 (±0.008) | 634 | 0.538 (±0.020) | 1122 | 0.513 (±0.014) | 1166 |
| `types/matrix_shapes.hlsl` | 1.629 (±0.041) | 3217 | 0.577 (±0.020) | 1243 | 1.838 (±0.068) | 3240 | 1.771 (±0.068) | 3351 |
| `types/min_precision.hlsl` | 0.291 (±0.007) | 675 | 0.148 (±0.003) | 386 | 0.321 (±0.012) | 699 | 0.304 (±0.007) | 721 |
<!-- end:inproc -->

"refused" marks a file the target does not support; it is left out rather than timed as a failure.

## Process time per entry point

Median of 10 warm runs in milliseconds, with the fastest and slowest run in brackets, for each entry point. "vs DXC" is DXC's median divided by the OneShader median.

<!-- begin:process-warm -->
| Entry point | DXC ms | NativeAOT ms | vs DXC | ReadyToRun ms | vs DXC | JIT ms | vs DXC |
|---|--:|--:|---|--:|---|--:|---|
| `2d/blit.hlsl:PSMain(ps)` | 7.99 (6.18–9.48) | 3.47 (2.64–3.91) | 2.30× faster | 51.6 (46.6–60.8) | 6.46× slower | 126 (115–162) | 15.8× slower |
| `2d/blit.hlsl:VSMain(vs)` | 7.94 (6.38–10.7) | 3.39 (2.87–5.30) | 2.34× faster | 54.5 (46.4–66.9) | 6.86× slower | 135 (117–155) | 17.0× slower |
| `2d/blur.hlsl:PSMain(ps)` | 8.75 (7.60–13.9) | 3.53 (2.89–4.88) | 2.48× faster | 57.2 (50.8–67.7) | 6.53× slower | 151 (132–186) | 17.3× slower |
| `2d/blur.hlsl:VSMain(vs)` | 7.81 (6.31–11.2) | 3.44 (2.82–5.00) | 2.27× faster | 55.9 (49.8–61.9) | 7.15× slower | 145 (124–159) | 18.5× slower |
| `2d/color_grade.hlsl:PSMain(ps)` | 8.86 (7.30–12.6) | 3.54 (2.97–4.36) | 2.50× faster | 57.8 (51.8–73.7) | 6.53× slower | 150 (134–173) | 16.9× slower |
| `2d/color_grade.hlsl:VSMain(vs)` | 7.85 (6.31–9.46) | 3.43 (2.72–5.62) | 2.29× faster | 53.9 (50.3–68.7) | 6.87× slower | 144 (127–162) | 18.3× slower |
| `2d/msdf_text.hlsl:PSMain(ps)` | 9.20 (7.09–12.0) | 3.87 (3.57–4.72) | 2.38× faster | 55.9 (50.6–67.0) | 6.07× slower | 146 (131–166) | 15.9× slower |
| `2d/msdf_text.hlsl:VSMain(vs)` | 8.39 (7.21–11.3) | 3.51 (2.97–4.36) | 2.39× faster | 55.1 (49.7–74.1) | 6.56× slower | 144 (128–153) | 17.2× slower |
| `2d/quad_ops.hlsl:PSMain(ps)` | 8.45 (7.19–9.36) | 3.69 (3.03–6.84) | 2.29× faster | 55.1 (49.1–102) | 6.52× slower | 139 (119–155) | 16.5× slower |
| `2d/quad_ops.hlsl:VSMain(vs)` | 7.07 (5.74–11.1) | 3.41 (2.78–6.94) | 2.07× faster | 52.1 (47.3–77.0) | 7.37× slower | 131 (118–208) | 18.6× slower |
| `2d/renderer/quad.hlsl:PSBlur(ps)` | 9.11 (6.92–30.1) | 4.09 (3.25–5.27) | 2.23× faster | 56.0 (51.3–113) | 6.14× slower | 153 (131–309) | 16.8× slower |
| `2d/renderer/quad.hlsl:PSGrade(ps)` | 10.1 (8.42–12.6) | 4.35 (3.83–11.9) | 2.32× faster | 58.6 (52.0–90.9) | 5.81× slower | 150 (134–289) | 14.9× slower |
| `2d/renderer/quad.hlsl:PSSprite(ps)` | 8.42 (7.89–18.9) | 3.88 (3.08–6.21) | 2.17× faster | 56.8 (50.0–144) | 6.74× slower | 145 (127–262) | 17.2× slower |
| `2d/renderer/quad.hlsl:VSMain(vs)` | 9.72 (7.79–25.9) | 4.16 (3.69–15.7) | 2.34× faster | 61.4 (52.3–130) | 6.32× slower | 152 (135–352) | 15.6× slower |
| `2d/renderer/tile.hlsl:PSFlat(ps)` | 10.3 (8.44–17.1) | 3.69 (3.22–4.78) | 2.79× faster | 60.8 (53.2–227) | 5.92× slower | 147 (135–306) | 14.3× slower |
| `2d/renderer/tile.hlsl:PSIds(ps)` | 10.7 (9.39–16.3) | 4.20 (3.50–5.32) | 2.54× faster | 59.4 (52.5–157) | 5.57× slower | 151 (135–293) | 14.2× slower |
| `2d/renderer/tile.hlsl:VSMain(vs)` | 11.3 (9.25–15.6) | 4.13 (3.48–17.1) | 2.74× faster | 57.1 (51.0–105) | 5.04× slower | 150 (133–353) | 13.3× slower |
| `2d/renderer/ui.hlsl:PSMain(ps)` | 17.6 (15.8–40.0) | 7.22 (6.24–49.9) | 2.43× faster | 63.8 (56.0–124) | 3.63× slower | 160 (144–291) | 9.09× slower |
| `2d/renderer/ui.hlsl:VSMain(vs)` | 11.0 (8.71–15.5) | 4.84 (4.25–6.17) | 2.27× faster | 60.5 (53.8–99.1) | 5.51× slower | 153 (136–215) | 13.9× slower |
| `2d/sdf_text.hlsl:PSMain(ps)` | 9.30 (6.87–14.8) | 3.61 (3.29–3.98) | 2.58× faster | 56.0 (50.1–67.1) | 6.02× slower | 144 (130–165) | 15.5× slower |
| `2d/sdf_text.hlsl:VSMain(vs)` | 8.03 (6.40–9.64) | 3.31 (2.82–5.76) | 2.43× faster | 54.9 (48.0–68.8) | 6.84× slower | 140 (124–164) | 17.4× slower |
| `2d/spec_const_pixel.hlsl:PSMain(ps)` | 7.74 (5.93–13.3) | 3.27 (2.72–6.55) | 2.37× faster | 53.4 (49.2–58.3) | 6.89× slower | 136 (120–150) | 17.6× slower |
| `2d/spec_const_pixel.hlsl:VSMain(vs)` | 7.00 (5.55–9.64) | 3.41 (2.76–3.94) | 2.05× faster | 53.9 (47.8–69.9) | 7.70× slower | 132 (118–143) | 18.9× slower |
| `2d/sprite.hlsl:PSMain(ps)` | 7.52 (6.45–10.2) | 3.29 (2.85–4.13) | 2.28× faster | 53.6 (48.7–62.9) | 7.13× slower | 138 (122–145) | 18.3× slower |
| `2d/sprite.hlsl:VSMain(vs)` | 8.24 (6.28–9.46) | 3.38 (2.88–4.04) | 2.44× faster | 53.1 (48.5–66.5) | 6.44× slower | 137 (123–145) | 16.6× slower |
| `2d/tilemap.hlsl:PSMain(ps)` | 8.46 (6.91–10.2) | 3.61 (3.00–4.17) | 2.34× faster | 55.1 (51.0–58.6) | 6.51× slower | 144 (130–170) | 17.0× slower |
| `2d/tilemap.hlsl:VSMain(vs)` | 8.59 (7.28–14.9) | 3.40 (3.25–4.14) | 2.53× faster | 53.7 (50.9–72.5) | 6.25× slower | 141 (128–159) | 16.4× slower |
| `2d/ui_rect.hlsl:PSMain(ps)` | 11.1 (10.8–14.3) | 4.34 (4.12–5.33) | 2.57× faster | 57.6 (54.2–61.6) | 5.18× slower | 150 (138–171) | 13.4× slower |
| `2d/ui_rect.hlsl:VSMain(vs)` | 8.02 (7.42–9.57) | 3.88 (3.55–6.03) | 2.07× faster | 57.3 (52.7–66.3) | 7.15× slower | 150 (136–170) | 18.7× slower |
| `3d/bloom_downsample.hlsl:PSMain(ps)` | 12.1 (10.8–13.7) | 5.79 (5.57–6.62) | 2.09× faster | 58.9 (54.6–67.0) | 4.85× slower | 153 (140–170) | 12.6× slower |
| `3d/bloom_downsample.hlsl:VSMain(vs)` | 8.06 (7.25–9.64) | 3.76 (3.16–5.30) | 2.15× faster | 55.0 (50.9–58.8) | 6.82× slower | 144 (127–169) | 17.8× slower |
| `3d/bloom_upsample.hlsl:PSMain(ps)` | 9.19 (7.72–13.8) | 3.80 (3.30–4.14) | 2.42× faster | 55.8 (49.3–63.7) | 6.08× slower | 137 (125–152) | 14.9× slower |
| `3d/bloom_upsample.hlsl:VSMain(vs)` | 7.96 (6.32–8.86) | 3.55 (2.96–3.83) | 2.24× faster | 52.5 (48.2–60.5) | 6.60× slower | 134 (120–142) | 16.8× slower |
| `3d/clustered_lights.hlsl:PSMain(ps)` | 11.7 (10.3–12.9) | 5.41 (4.85–6.86) | 2.16× faster | 60.4 (54.4–77.8) | 5.16× slower | 159 (139–183) | 13.6× slower |
| `3d/clustered_lights.hlsl:VSMain(vs)` | 8.46 (7.00–9.30) | 4.03 (3.25–7.62) | 2.10× faster | 58.1 (51.1–63.8) | 6.86× slower | 150 (133–167) | 17.7× slower |
| `3d/ibl.hlsl:PSMain(ps)` | 9.76 (8.08–13.2) | 4.24 (3.74–5.58) | 2.30× faster | 59.0 (52.9–70.4) | 6.04× slower | 149 (138–165) | 15.3× slower |
| `3d/ibl.hlsl:PSSky(ps)` | 8.78 (7.59–11.0) | 3.89 (3.52–6.55) | 2.26× faster | 57.0 (53.2–72.1) | 6.50× slower | 156 (137–166) | 17.7× slower |
| `3d/ibl.hlsl:VSMain(vs)` | 9.03 (7.29–17.9) | 4.08 (3.53–4.82) | 2.21× faster | 57.0 (51.6–69.8) | 6.31× slower | 149 (132–167) | 16.5× slower |
| `3d/ibl.hlsl:VSSky(vs)` | 8.98 (7.34–11.8) | 3.89 (3.36–4.82) | 2.31× faster | 55.8 (50.8–64.3) | 6.21× slower | 146 (133–157) | 16.3× slower |
| `3d/pbr_forward.hlsl:PSMain(ps)` | 13.9 (12.3–15.8) | 5.98 (5.68–6.73) | 2.33× faster | 62.7 (57.0–71.5) | 4.51× slower | 168 (148–179) | 12.1× slower |
| `3d/pbr_forward.hlsl:VSMain(vs)` | 9.52 (7.79–10.1) | 4.36 (3.84–5.77) | 2.18× faster | 58.7 (53.8–68.5) | 6.16× slower | 154 (140–172) | 16.1× slower |
| `3d/push_lit.hlsl:PSMain(ps)` | 7.83 (6.29–8.94) | 3.50 (3.23–5.18) | 2.23× faster | 52.9 (50.4–61.6) | 6.76× slower | 142 (129–162) | 18.1× slower |
| `3d/push_lit.hlsl:VSMain(vs)` | 8.07 (6.17–10.8) | 3.45 (2.98–4.56) | 2.34× faster | 55.6 (51.5–66.5) | 6.89× slower | 142 (125–149) | 17.5× slower |
| `3d/shadow_cascades.hlsl:PSMain(ps)` | 13.3 (11.2–17.6) | 4.66 (4.20–8.73) | 2.86× faster | 60.4 (53.5–68.4) | 4.53× slower | 159 (144–173) | 11.9× slower |
| `3d/shadow_cascades.hlsl:PSSpiral(ps)` | 13.6 (11.9–15.0) | 4.99 (4.06–6.90) | 2.72× faster | 59.8 (55.9–65.3) | 4.41× slower | 160 (142–166) | 11.8× slower |
| `3d/shadow_cascades.hlsl:VSMain(vs)` | 9.16 (7.04–11.5) | 3.91 (3.50–4.62) | 2.34× faster | 57.1 (52.8–65.2) | 6.24× slower | 149 (137–157) | 16.3× slower |
| `3d/shadow_depth.hlsl:VSMain(vs)` | 7.39 (6.71–9.43) | 3.32 (2.69–4.12) | 2.23× faster | 53.3 (49.2–67.1) | 7.22× slower | 138 (122–147) | 18.7× slower |
| `3d/skinned.hlsl:PSMain(ps)` | 7.73 (6.68–11.4) | 3.69 (3.36–8.75) | 2.10× faster | 55.0 (50.6–59.0) | 7.11× slower | 143 (127–161) | 18.5× slower |
| `3d/skinned.hlsl:VSMain(vs)` | 8.41 (7.59–13.8) | 3.92 (3.34–4.86) | 2.14× faster | 54.4 (48.4–68.5) | 6.48× slower | 137 (125–182) | 16.3× slower |
| `3d/ssao.hlsl:PSMain(ps)` | 11.1 (10.0–12.1) | 4.29 (3.79–4.54) | 2.59× faster | 57.9 (54.7–66.4) | 5.21× slower | 156 (141–174) | 14.1× slower |
| `3d/ssao.hlsl:VSMain(vs)` | 8.47 (8.07–9.85) | 3.71 (3.11–6.31) | 2.28× faster | 57.3 (51.0–67.1) | 6.77× slower | 147 (135–165) | 17.4× slower |
| `3d/stage_io.hlsl:PSMain(ps)` | 9.18 (8.32–10.8) | 3.64 (3.31–4.47) | 2.52× faster | 57.4 (52.1–66.2) | 6.25× slower | 144 (129–152) | 15.6× slower |
| `3d/stage_io.hlsl:VSMain(vs)` | 8.94 (8.51–12.0) | 3.74 (3.46–5.15) | 2.39× faster | 54.8 (50.7–81.5) | 6.13× slower | 138 (127–180) | 15.5× slower |
| `3d/tonemap.hlsl:PSMain(ps)` | 10.0 (9.20–14.8) | 4.21 (3.67–6.57) | 2.39× faster | 56.7 (53.5–71.4) | 5.64× slower | 149 (139–181) | 14.9× slower |
| `3d/tonemap.hlsl:VSMain(vs)` | 8.20 (7.26–11.9) | 3.62 (3.30–9.23) | 2.26× faster | 54.7 (49.3–59.6) | 6.68× slower | 146 (130–171) | 17.8× slower |
| `compute/append_consume.hlsl:CSMain(cs)` | 8.04 (6.59–12.0) | 3.28 (3.10–4.55) | 2.45× faster | 52.0 (47.6–69.9) | 6.46× slower | 135 (121–152) | 16.9× slower |
| `compute/atomics_signed.hlsl:CSMain(cs)` | 9.71 (8.81–14.0) | 4.39 (3.92–7.10) | 2.21× faster | 56.6 (51.6–65.0) | 5.83× slower | 139 (127–152) | 14.3× slower |
| `compute/cluster_build.hlsl:CSMain(cs)` | 9.25 (8.16–10.8) | 4.03 (3.79–9.97) | 2.29× faster | 58.9 (52.3–67.1) | 6.37× slower | 155 (134–164) | 16.7× slower |
| `compute/cull_instances.hlsl:CSMain(cs)` | 10.2 (8.55–12.6) | 4.09 (3.46–5.98) | 2.50× faster | 59.3 (52.8–65.7) | 5.80× slower | 153 (139–172) | 14.9× slower |
| `compute/depth_bounds.hlsl:CSMain(cs)` | 9.61 (7.72–12.7) | 3.61 (3.06–4.24) | 2.66× faster | 55.8 (50.8–70.0) | 5.80× slower | 149 (133–162) | 15.5× slower |
| `compute/dot4_packed.hlsl:Dot4(cs)` | 7.53 (5.93–10.5) | 3.42 (2.77–4.23) | 2.20× faster | 52.9 (48.0–65.0) | 7.03× slower | 129 (116–141) | 17.1× slower |
| `compute/float_extremes.hlsl:CSMain(cs)` | 8.05 (6.67–11.3) | 3.52 (3.19–4.52) | 2.29× faster | 52.6 (47.6–60.3) | 6.54× slower | 132 (117–143) | 16.4× slower |
| `compute/frac_tanh_edges.hlsl:CSMain(cs)` | 6.93 (5.68–9.65) | 3.38 (2.78–3.88) | 2.05× faster | 51.7 (46.7–73.8) | 7.46× slower | 127 (116–145) | 18.3× slower |
| `compute/group_return_barrier.hlsl:CSMain(cs)` | 8.10 (6.06–11.0) | 3.60 (2.88–4.09) | 2.25× faster | 54.2 (49.6–57.7) | 6.70× slower | 132 (121–152) | 16.3× slower |
| `compute/histogram.hlsl:CSMain(cs)` | 7.73 (6.22–10.2) | 3.61 (2.97–4.79) | 2.14× faster | 57.9 (50.9–71.4) | 7.49× slower | 139 (124–148) | 18.0× slower |
| `compute/ibl_prefilter.hlsl:CSMain(cs)` | 13.2 (11.3–16.9) | 5.16 (4.46–6.33) | 2.55× faster | 62.4 (53.9–76.7) | 4.74× slower | 156 (141–175) | 11.9× slower |
| `compute/image_filter.hlsl:CSMain(cs)` | 10.1 (9.80–13.0) | 3.96 (3.50–5.10) | 2.55× faster | 59.3 (49.9–69.1) | 5.87× slower | 148 (132–172) | 14.6× slower |
| `compute/light_cull.hlsl:CSMain(cs)` | 9.09 (7.85–10.2) | 3.76 (3.31–4.26) | 2.42× faster | 58.8 (51.6–73.7) | 6.48× slower | 154 (132–165) | 16.9× slower |
| `compute/load_offset.hlsl:CSMain(cs)` | 7.73 (6.90–10.6) | 3.23 (2.83–5.72) | 2.40× faster | 49.7 (46.7–54.3) | 6.43× slower | 130 (116–152) | 16.8× slower |
| `compute/particles.hlsl:CSMain(cs)` | 8.89 (7.79–14.0) | 3.77 (3.45–5.58) | 2.36× faster | 61.4 (53.5–79.4) | 6.91× slower | 147 (133–167) | 16.5× slower |
| `compute/prefix_sum.hlsl:CSMain(cs)` | 8.06 (6.68–12.5) | 3.58 (3.15–4.18) | 2.25× faster | 56.4 (49.1–64.0) | 7.00× slower | 141 (121–169) | 17.5× slower |
| `compute/push_kernel.hlsl:CSMain(cs)` | 7.69 (6.65–10.1) | 3.52 (2.84–4.73) | 2.19× faster | 55.3 (46.9–65.9) | 7.19× slower | 133 (120–142) | 17.3× slower |
| `compute/rem_negative.hlsl:CSMain(cs)` | 7.70 (6.41–10.9) | 3.62 (2.98–10.3) | 2.13× faster | 54.2 (48.6–70.7) | 7.04× slower | 135 (118–156) | 17.5× slower |
| `compute/shared_rw_entries.hlsl:Sum(cs)` | 6.89 (5.51–9.78) | 3.11 (2.78–4.18) | 2.22× faster | 49.7 (43.8–60.3) | 7.21× slower | 129 (112–154) | 18.7× slower |
| `compute/spec_const_compute.hlsl:CSMain(cs)` | 7.84 (6.82–9.31) | 3.41 (3.15–4.75) | 2.30× faster | 52.6 (46.9–62.6) | 6.72× slower | 138 (116–148) | 17.6× slower |
| `compute/stage_layouts.hlsl:CSMain(cs)` | 8.85 (7.58–12.4) | 3.96 (3.17–10.0) | 2.23× faster | 60.4 (48.2–70.1) | 6.82× slower | 142 (127–163) | 16.1× slower |
| `compute/wave_ballot.hlsl:CSMain(cs)` | 11.8 (10.1–13.2) | 4.36 (3.60–4.90) | 2.71× faster | 61.2 (49.3–80.9) | 5.18× slower | 148 (128–179) | 12.6× slower |
| `compute/wave_reduce.hlsl:CSMain(cs)` | 11.1 (10.5–15.3) | 4.90 (4.26–5.64) | 2.26× faster | 59.0 (54.2–70.9) | 5.32× slower | 153 (132–161) | 13.8× slower |
| `compute/wave_scan_compact.hlsl:CSMain(cs)` | 9.57 (8.01–14.9) | 4.22 (3.57–6.79) | 2.27× faster | 58.8 (50.5–73.3) | 6.15× slower | 152 (128–170) | 15.9× slower |
| `lang/bindless_buffers.hlsl:CSMain(cs)` | 10.2 (7.17–15.0) | 3.63 (3.32–5.19) | 2.81× faster | 56.4 (50.2–68.3) | 5.54× slower | 149 (129–166) | 14.6× slower |
| `lang/bindless_heap.hlsl:CSMain(cs)` | 10.2 (8.57–13.5) | 3.96 (3.39–6.86) | 2.58× faster | 59.7 (53.4–74.3) | 5.84× slower | 156 (136–168) | 15.3× slower |
| `lang/bindless_textures.hlsl:PSMain(ps)` | 8.80 (7.56–13.3) | 3.82 (2.96–4.88) | 2.30× faster | 55.8 (49.1–62.6) | 6.34× slower | 144 (126–166) | 16.4× slower |
| `lang/bindless_textures.hlsl:VSMain(vs)` | 8.93 (6.62–10.8) | 3.54 (3.12–4.81) | 2.52× faster | 53.7 (48.5–70.3) | 6.01× slower | 136 (123–145) | 15.3× slower |
| `lang/bit_fields.hlsl:CSMain(cs)` | 8.71 (8.02–14.3) | 3.85 (3.47–4.76) | 2.26× faster | 58.1 (49.2–69.3) | 6.67× slower | 149 (128–166) | 17.1× slower |
| `lang/continue_unrolled.hlsl:Main(cs)` | 7.88 (6.76–10.8) | 3.38 (2.88–4.46) | 2.33× faster | 53.7 (45.4–69.6) | 6.82× slower | 131 (113–143) | 16.7× slower |
| `lang/declaration_forms.hlsl:CSMain(cs)` | 8.75 (7.43–12.9) | 4.10 (3.55–5.44) | 2.13× faster | 57.2 (52.8–66.9) | 6.54× slower | 147 (131–171) | 16.8× slower |
| `lang/inheritance.hlsl:CSMain(cs)` | 9.79 (7.88–12.6) | 3.97 (3.62–5.80) | 2.47× faster | 57.9 (50.5–70.6) | 5.91× slower | 148 (131–167) | 15.2× slower |
| `lang/loop_exits.hlsl:CSMain(cs)` | 21.6 (19.2–27.2) | 8.50 (7.76–18.0) | 2.55× faster | 61.0 (55.7–76.8) | 2.82× slower | 156 (135–187) | 7.21× slower |
| `lang/members.hlsl:CSMain(cs)` | 9.17 (7.41–13.8) | 4.28 (3.82–6.19) | 2.14× faster | 55.7 (50.0–60.8) | 6.07× slower | 150 (133–165) | 16.4× slower |
| `lang/operators.hlsl:CSMain(cs)` | 11.1 (9.92–15.2) | 4.96 (4.48–6.35) | 2.23× faster | 57.4 (52.9–67.2) | 5.19× slower | 148 (131–164) | 13.4× slower |
| `lang/precise_math.hlsl:CSMain(cs)` | 8.10 (7.55–9.23) | 3.56 (3.11–4.37) | 2.28× faster | 52.8 (46.5–59.5) | 6.52× slower | 133 (117–149) | 16.4× slower |
| `lang/resource_arrays.hlsl:CSMain(cs)` | 9.71 (8.38–10.7) | 3.96 (3.38–5.47) | 2.45× faster | 57.9 (51.8–65.6) | 5.96× slower | 153 (134–169) | 15.8× slower |
| `lang/resource_locals.hlsl:CSMain(cs)` | 10.2 (8.65–15.2) | 3.98 (3.25–5.38) | 2.56× faster | 57.4 (53.5–73.1) | 5.62× slower | 154 (131–166) | 15.1× slower |
| `lang/sizeof_static.hlsl:CSMain(cs)` | 8.19 (6.84–10.6) | 4.39 (3.35–7.28) | 1.87× faster | 55.3 (50.5–61.3) | 6.75× slower | 146 (131–165) | 17.9× slower |
| `lang/statics_and_literals.hlsl:CSMain(cs)` | 10.4 (8.01–14.2) | 4.45 (3.88–5.60) | 2.33× faster | 60.0 (53.6–69.2) | 5.77× slower | 158 (139–180) | 15.2× slower |
| `lang/switch_flow.hlsl:CSMain(cs)` | 9.40 (8.27–10.3) | 4.21 (3.67–5.09) | 2.24× faster | 56.1 (49.6–60.7) | 5.97× slower | 136 (124–162) | 14.5× slower |
| `lang/tbuffer.hlsl:CSMain(cs)` | 7.67 (6.34–9.48) | 3.67 (2.94–4.63) | 2.09× faster | 57.0 (49.3–60.8) | 7.43× slower | 143 (125–151) | 18.6× slower |
| `lang/templates.hlsl:CSMain(cs)` | 10.4 (8.35–15.0) | 4.80 (4.18–5.79) | 2.17× faster | 60.2 (52.6–67.4) | 5.77× slower | 164 (140–182) | 15.7× slower |
| `types/byte_address_aggregates.hlsl:CSMain(cs)` | 11.0 (9.33–14.9) | 4.37 (3.92–5.26) | 2.52× faster | 53.9 (49.0–69.9) | 4.89× slower | 145 (121–156) | 13.2× slower |
| `types/byte_address_atomic64_minmax.hlsl:CSMain(cs)` | 7.18 (6.46–8.38) | 3.42 (2.71–4.58) | 2.10× faster | 51.2 (46.5–63.0) | 7.13× slower | 120 (109–141) | 16.8× slower |
| `types/byte_address_struct.hlsl:CSMain(cs)` | 8.59 (7.09–10.7) | 3.63 (3.23–4.47) | 2.37× faster | 56.2 (46.9–66.5) | 6.55× slower | 131 (118–143) | 15.3× slower |
| `types/byte_address_wide.hlsl:CSMain(cs)` | 8.45 (7.07–11.3) | 3.51 (2.99–4.94) | 2.41× faster | 52.5 (45.4–60.3) | 6.22× slower | 129 (119–146) | 15.3× slower |
| `types/double_math.hlsl:CSMain(cs)` | 10.9 (9.42–12.9) | 4.87 (3.88–5.42) | 2.24× faster | 59.5 (51.4–73.4) | 5.45× slower | 146 (132–161) | 13.4× slower |
| `types/half_math.hlsl:CSMain(cs)[ONESHADER_16BIT=1]` | 10.8 (9.38–14.1) | 4.20 (3.36–4.68) | 2.58× faster | 57.1 (51.5–60.2) | 5.27× slower | 143 (131–167) | 13.2× slower |
| `types/int16.hlsl:CSMain(cs)[ONESHADER_16BIT=1]` | 11.2 (9.25–15.7) | 4.31 (4.04–5.90) | 2.60× faster | 57.7 (53.2–67.0) | 5.14× slower | 147 (133–164) | 13.1× slower |
| `types/int64.hlsl:CSMain(cs)` | 12.1 (11.4–16.7) | 5.20 (4.43–5.88) | 2.32× faster | 60.4 (54.6–70.3) | 5.01× slower | 156 (142–165) | 12.9× slower |
| `types/int64_atomic.hlsl:CSMain(cs)` | 7.38 (6.94–11.1) | 3.61 (2.87–4.75) | 2.05× faster | 52.5 (48.0–62.0) | 7.12× slower | 135 (122–158) | 18.3× slower |
| `types/matrices_int_bool.hlsl:CSMain(cs)` | 10.9 (10.3–17.7) | 4.19 (3.65–5.09) | 2.62× faster | 61.0 (53.8–71.1) | 5.58× slower | 151 (136–162) | 13.8× slower |
| `types/matrix_shapes.hlsl:CSMain(cs)` | 13.3 (11.7–17.0) | 6.06 (5.73–8.58) | 2.20× faster | 60.5 (52.1–68.9) | 4.54× slower | 145 (133–168) | 10.9× slower |
| `types/min_precision.hlsl:CSMain(cs)` | 9.44 (7.42–10.6) | 3.98 (3.44–7.16) | 2.37× faster | 58.3 (50.3–71.7) | 6.18× slower | 143 (126–167) | 15.2× slower |
<!-- end:process-warm -->

### Cold runs

The first run of each entry point after the corpus was copied to a fresh directory, one sample each (no spread to show). The page cache was not dropped (that needs privileges the benchmark does not use), so "cold" here means first run, not a cold disk: the JIT and ReadyToRun builds pay for loading and compiling code on every process start, and every process, warm or cold, is a new process.

<!-- begin:process-cold -->
| Entry point | DXC ms | NativeAOT ms | vs DXC | ReadyToRun ms | vs DXC | JIT ms | vs DXC |
|---|--:|--:|---|--:|---|--:|---|
| `2d/blit.hlsl:PSMain(ps)` | 9.45 | 6.80 | 1.39× faster | 54.8 | 5.80× slower | 128 | 13.6× slower |
| `2d/blit.hlsl:VSMain(vs)` | 7.65 | 3.50 | 2.19× faster | 50.0 | 6.53× slower | 127 | 16.5× slower |
| `2d/blur.hlsl:PSMain(ps)` | 9.08 | 3.56 | 2.55× faster | 55.7 | 6.13× slower | 141 | 15.6× slower |
| `2d/blur.hlsl:VSMain(vs)` | 7.92 | 3.60 | 2.20× faster | 52.3 | 6.61× slower | 135 | 17.0× slower |
| `2d/color_grade.hlsl:PSMain(ps)` | 8.54 | 3.80 | 2.25× faster | 54.4 | 6.36× slower | 149 | 17.4× slower |
| `2d/color_grade.hlsl:VSMain(vs)` | 8.01 | 3.33 | 2.41× faster | 52.2 | 6.52× slower | 139 | 17.3× slower |
| `2d/msdf_text.hlsl:PSMain(ps)` | 8.50 | 3.56 | 2.39× faster | 53.5 | 6.30× slower | 137 | 16.1× slower |
| `2d/msdf_text.hlsl:VSMain(vs)` | 8.16 | 3.42 | 2.38× faster | 53.0 | 6.49× slower | 133 | 16.3× slower |
| `2d/quad_ops.hlsl:PSMain(ps)` | 7.90 | 3.24 | 2.44× faster | 49.7 | 6.30× slower | 121 | 15.4× slower |
| `2d/quad_ops.hlsl:VSMain(vs)` | 7.00 | 3.13 | 2.24× faster | 49.6 | 7.08× slower | 123 | 17.5× slower |
| `2d/renderer/quad.hlsl:PSBlur(ps)` | 9.52 | 4.49 | 2.12× faster | 56.3 | 5.92× slower | 153 | 16.1× slower |
| `2d/renderer/quad.hlsl:PSGrade(ps)` | 9.43 | 3.91 | 2.42× faster | 57.4 | 6.08× slower | 144 | 15.3× slower |
| `2d/renderer/quad.hlsl:PSSprite(ps)` | 9.06 | 4.63 | 1.96× faster | 52.2 | 5.76× slower | 137 | 15.1× slower |
| `2d/renderer/quad.hlsl:VSMain(vs)` | 9.80 | 4.20 | 2.33× faster | 59.9 | 6.11× slower | 160 | 16.3× slower |
| `2d/renderer/tile.hlsl:PSFlat(ps)` | 10.4 | 3.95 | 2.64× faster | 56.0 | 5.37× slower | 151 | 14.4× slower |
| `2d/renderer/tile.hlsl:PSIds(ps)` | 10.7 | 4.34 | 2.48× faster | 56.2 | 5.23× slower | 154 | 14.3× slower |
| `2d/renderer/tile.hlsl:VSMain(vs)` | 13.2 | 3.72 | 3.55× faster | 57.3 | 4.34× slower | 149 | 11.3× slower |
| `2d/renderer/ui.hlsl:PSMain(ps)` | 18.0 | 7.36 | 2.45× faster | 61.4 | 3.41× slower | 163 | 9.03× slower |
| `2d/renderer/ui.hlsl:VSMain(vs)` | 10.9 | 5.28 | 2.06× faster | 56.2 | 5.18× slower | 154 | 14.2× slower |
| `2d/sdf_text.hlsl:PSMain(ps)` | 8.71 | 3.75 | 2.32× faster | 53.2 | 6.11× slower | 153 | 17.5× slower |
| `2d/sdf_text.hlsl:VSMain(vs)` | 8.26 | 3.24 | 2.55× faster | 53.1 | 6.43× slower | 135 | 16.3× slower |
| `2d/spec_const_pixel.hlsl:PSMain(ps)` | 7.26 | 3.64 | 1.99× faster | 50.5 | 6.96× slower | 126 | 17.3× slower |
| `2d/spec_const_pixel.hlsl:VSMain(vs)` | 7.22 | 3.41 | 2.11× faster | 51.6 | 7.15× slower | 129 | 17.9× slower |
| `2d/sprite.hlsl:PSMain(ps)` | 8.06 | 3.16 | 2.55× faster | 56.3 | 6.98× slower | 130 | 16.2× slower |
| `2d/sprite.hlsl:VSMain(vs)` | 9.38 | 4.20 | 2.24× faster | 68.0 | 7.24× slower | 143 | 15.3× slower |
| `2d/tilemap.hlsl:PSMain(ps)` | 9.05 | 3.74 | 2.42× faster | 66.2 | 7.32× slower | 154 | 17.0× slower |
| `2d/tilemap.hlsl:VSMain(vs)` | 8.73 | 3.78 | 2.31× faster | 58.0 | 6.64× slower | 147 | 16.8× slower |
| `2d/ui_rect.hlsl:PSMain(ps)` | 12.2 | 5.07 | 2.41× faster | 60.9 | 4.98× slower | 152 | 12.4× slower |
| `2d/ui_rect.hlsl:VSMain(vs)` | 8.59 | 4.66 | 1.84× faster | 55.7 | 6.49× slower | 150 | 17.5× slower |
| `3d/bloom_downsample.hlsl:PSMain(ps)` | 12.3 | 6.54 | 1.88× faster | 61.3 | 4.99× slower | 158 | 12.9× slower |
| `3d/bloom_downsample.hlsl:VSMain(vs)` | 8.91 | 3.80 | 2.35× faster | 63.6 | 7.13× slower | 146 | 16.4× slower |
| `3d/bloom_upsample.hlsl:PSMain(ps)` | 8.99 | 4.02 | 2.24× faster | 53.9 | 6.00× slower | 143 | 15.9× slower |
| `3d/bloom_upsample.hlsl:VSMain(vs)` | 8.11 | 3.10 | 2.62× faster | 53.8 | 6.63× slower | 133 | 16.5× slower |
| `3d/clustered_lights.hlsl:PSMain(ps)` | 11.6 | 5.45 | 2.13× faster | 62.1 | 5.34× slower | 171 | 14.7× slower |
| `3d/clustered_lights.hlsl:VSMain(vs)` | 8.46 | 3.98 | 2.13× faster | 61.8 | 7.31× slower | 157 | 18.6× slower |
| `3d/ibl.hlsl:PSMain(ps)` | 9.98 | 4.83 | 2.07× faster | 59.8 | 5.99× slower | 154 | 15.4× slower |
| `3d/ibl.hlsl:PSSky(ps)` | 9.65 | 3.80 | 2.54× faster | 64.6 | 6.70× slower | 156 | 16.2× slower |
| `3d/ibl.hlsl:VSMain(vs)` | 9.31 | 4.01 | 2.32× faster | 56.7 | 6.09× slower | 151 | 16.2× slower |
| `3d/ibl.hlsl:VSSky(vs)` | 8.99 | 3.63 | 2.47× faster | 60.1 | 6.69× slower | 157 | 17.5× slower |
| `3d/pbr_forward.hlsl:PSMain(ps)` | 16.5 | 6.17 | 2.67× faster | 68.5 | 4.16× slower | 166 | 10.1× slower |
| `3d/pbr_forward.hlsl:VSMain(vs)` | 9.76 | 4.19 | 2.33× faster | 61.6 | 6.31× slower | 159 | 16.3× slower |
| `3d/push_lit.hlsl:PSMain(ps)` | 8.08 | 3.52 | 2.29× faster | 51.8 | 6.41× slower | 149 | 18.4× slower |
| `3d/push_lit.hlsl:VSMain(vs)` | 8.21 | 3.98 | 2.06× faster | 54.4 | 6.63× slower | 146 | 17.8× slower |
| `3d/shadow_cascades.hlsl:PSMain(ps)` | 16.4 | 4.76 | 3.46× faster | 62.0 | 3.77× slower | 185 | 11.2× slower |
| `3d/shadow_cascades.hlsl:PSSpiral(ps)` | 13.7 | 4.52 | 3.03× faster | 65.2 | 4.76× slower | 161 | 11.7× slower |
| `3d/shadow_cascades.hlsl:VSMain(vs)` | 10.1 | 3.98 | 2.53× faster | 56.4 | 5.58× slower | 157 | 15.6× slower |
| `3d/shadow_depth.hlsl:VSMain(vs)` | 7.83 | 2.97 | 2.64× faster | 52.1 | 6.66× slower | 141 | 18.0× slower |
| `3d/skinned.hlsl:PSMain(ps)` | 7.63 | 3.32 | 2.30× faster | 54.7 | 7.17× slower | 143 | 18.7× slower |
| `3d/skinned.hlsl:VSMain(vs)` | 8.65 | 3.72 | 2.33× faster | 61.9 | 7.16× slower | 141 | 16.3× slower |
| `3d/ssao.hlsl:PSMain(ps)` | 12.5 | 4.53 | 2.76× faster | 58.1 | 4.64× slower | 168 | 13.4× slower |
| `3d/ssao.hlsl:VSMain(vs)` | 8.55 | 3.52 | 2.43× faster | 59.7 | 6.98× slower | 151 | 17.6× slower |
| `3d/stage_io.hlsl:PSMain(ps)` | 9.37 | 4.01 | 2.34× faster | 56.6 | 6.03× slower | 144 | 15.3× slower |
| `3d/stage_io.hlsl:VSMain(vs)` | 9.85 | 4.16 | 2.37× faster | 57.5 | 5.84× slower | 147 | 14.9× slower |
| `3d/tonemap.hlsl:PSMain(ps)` | 9.97 | 4.49 | 2.22× faster | 60.4 | 6.06× slower | 172 | 17.3× slower |
| `3d/tonemap.hlsl:VSMain(vs)` | 8.47 | 4.06 | 2.09× faster | 56.1 | 6.63× slower | 152 | 17.9× slower |
| `compute/append_consume.hlsl:CSMain(cs)` | 8.20 | 3.63 | 2.26× faster | 65.1 | 7.94× slower | 172 | 21.0× slower |
| `compute/atomics_signed.hlsl:CSMain(cs)` | 13.6 | 4.75 | 2.85× faster | 69.0 | 5.09× slower | 160 | 11.8× slower |
| `compute/cluster_build.hlsl:CSMain(cs)` | 10.3 | 4.36 | 2.36× faster | 70.6 | 6.87× slower | 156 | 15.2× slower |
| `compute/cull_instances.hlsl:CSMain(cs)` | 10.0 | 4.27 | 2.34× faster | 60.6 | 6.06× slower | 161 | 16.1× slower |
| `compute/depth_bounds.hlsl:CSMain(cs)` | 11.0 | 3.70 | 2.98× faster | 60.6 | 5.51× slower | 152 | 13.8× slower |
| `compute/dot4_packed.hlsl:Dot4(cs)` | 12.5 | 4.66 | 2.68× faster | 58.6 | 4.68× slower | 133 | 10.6× slower |
| `compute/float_extremes.hlsl:CSMain(cs)` | 9.52 | 3.97 | 2.40× faster | 60.1 | 6.31× slower | 135 | 14.2× slower |
| `compute/frac_tanh_edges.hlsl:CSMain(cs)` | 7.70 | 3.98 | 1.93× faster | 57.8 | 7.50× slower | 136 | 17.6× slower |
| `compute/group_return_barrier.hlsl:CSMain(cs)` | 8.42 | 3.38 | 2.49× faster | 59.7 | 7.09× slower | 144 | 17.1× slower |
| `compute/histogram.hlsl:CSMain(cs)` | 7.66 | 3.78 | 2.03× faster | 56.4 | 7.36× slower | 154 | 20.1× slower |
| `compute/ibl_prefilter.hlsl:CSMain(cs)` | 13.4 | 5.40 | 2.49× faster | 61.5 | 4.57× slower | 159 | 11.8× slower |
| `compute/image_filter.hlsl:CSMain(cs)` | 10.6 | 4.88 | 2.17× faster | 58.4 | 5.51× slower | 147 | 13.9× slower |
| `compute/light_cull.hlsl:CSMain(cs)` | 10.6 | 4.71 | 2.24× faster | 60.1 | 5.70× slower | 159 | 15.0× slower |
| `compute/load_offset.hlsl:CSMain(cs)` | 7.87 | 3.05 | 2.58× faster | 48.4 | 6.16× slower | 125 | 15.8× slower |
| `compute/particles.hlsl:CSMain(cs)` | 9.40 | 3.68 | 2.55× faster | 56.9 | 6.06× slower | 143 | 15.2× slower |
| `compute/prefix_sum.hlsl:CSMain(cs)` | 7.77 | 4.61 | 1.68× faster | 69.7 | 8.98× slower | 135 | 17.4× slower |
| `compute/push_kernel.hlsl:CSMain(cs)` | 7.43 | 3.26 | 2.28× faster | 51.8 | 6.98× slower | 127 | 17.1× slower |
| `compute/rem_negative.hlsl:CSMain(cs)` | 7.93 | 4.06 | 1.96× faster | 51.7 | 6.51× slower | 123 | 15.5× slower |
| `compute/shared_rw_entries.hlsl:Sum(cs)` | 7.29 | 3.10 | 2.35× faster | 48.8 | 6.70× slower | 121 | 16.6× slower |
| `compute/spec_const_compute.hlsl:CSMain(cs)` | 8.33 | 3.40 | 2.45× faster | 52.5 | 6.31× slower | 124 | 14.9× slower |
| `compute/stage_layouts.hlsl:CSMain(cs)` | 9.03 | 3.55 | 2.54× faster | 54.2 | 5.99× slower | 132 | 14.6× slower |
| `compute/wave_ballot.hlsl:CSMain(cs)` | 12.3 | 4.03 | 3.04× faster | 53.0 | 4.32× slower | 132 | 10.8× slower |
| `compute/wave_reduce.hlsl:CSMain(cs)` | 11.2 | 4.93 | 2.28× faster | 58.3 | 5.20× slower | 150 | 13.4× slower |
| `compute/wave_scan_compact.hlsl:CSMain(cs)` | 9.37 | 3.88 | 2.41× faster | 53.5 | 5.71× slower | 145 | 15.5× slower |
| `lang/bindless_buffers.hlsl:CSMain(cs)` | 7.92 | 3.73 | 2.12× faster | 52.9 | 6.68× slower | 135 | 17.1× slower |
| `lang/bindless_heap.hlsl:CSMain(cs)` | 9.11 | 3.85 | 2.37× faster | 54.3 | 5.96× slower | 139 | 15.2× slower |
| `lang/bindless_textures.hlsl:PSMain(ps)` | 8.94 | 3.19 | 2.81× faster | 50.7 | 5.67× slower | 132 | 14.8× slower |
| `lang/bindless_textures.hlsl:VSMain(vs)` | 8.23 | 3.35 | 2.46× faster | 50.5 | 6.14× slower | 125 | 15.2× slower |
| `lang/bit_fields.hlsl:CSMain(cs)` | 7.26 | 3.64 | 2.00× faster | 54.9 | 7.57× slower | 135 | 18.6× slower |
| `lang/continue_unrolled.hlsl:Main(cs)` | 6.81 | 2.85 | 2.39× faster | 47.5 | 6.97× slower | 117 | 17.2× slower |
| `lang/declaration_forms.hlsl:CSMain(cs)` | 8.11 | 3.90 | 2.08× faster | 52.6 | 6.49× slower | 142 | 17.5× slower |
| `lang/inheritance.hlsl:CSMain(cs)` | 7.85 | 4.03 | 1.95× faster | 52.6 | 6.69× slower | 137 | 17.5× slower |
| `lang/loop_exits.hlsl:CSMain(cs)` | 21.5 | 8.07 | 2.66× faster | 56.5 | 2.63× slower | 139 | 6.47× slower |
| `lang/members.hlsl:CSMain(cs)` | 8.54 | 3.72 | 2.30× faster | 51.4 | 6.02× slower | 138 | 16.1× slower |
| `lang/operators.hlsl:CSMain(cs)` | 10.2 | 4.52 | 2.25× faster | 52.9 | 5.20× slower | 135 | 13.3× slower |
| `lang/precise_math.hlsl:CSMain(cs)` | 7.15 | 3.05 | 2.34× faster | 47.3 | 6.62× slower | 120 | 16.8× slower |
| `lang/resource_arrays.hlsl:CSMain(cs)` | 8.36 | 4.15 | 2.01× faster | 50.1 | 5.99× slower | 134 | 16.1× slower |
| `lang/resource_locals.hlsl:CSMain(cs)` | 9.50 | 3.59 | 2.65× faster | 51.2 | 5.39× slower | 134 | 14.1× slower |
| `lang/sizeof_static.hlsl:CSMain(cs)` | 6.99 | 3.26 | 2.14× faster | 50.2 | 7.18× slower | 127 | 18.1× slower |
| `lang/statics_and_literals.hlsl:CSMain(cs)` | 7.91 | 4.21 | 1.88× faster | 53.9 | 6.81× slower | 139 | 17.6× slower |
| `lang/switch_flow.hlsl:CSMain(cs)` | 9.18 | 3.80 | 2.42× faster | 49.5 | 5.39× slower | 123 | 13.3× slower |
| `lang/tbuffer.hlsl:CSMain(cs)` | 6.70 | 3.24 | 2.07× faster | 48.6 | 7.25× slower | 124 | 18.5× slower |
| `lang/templates.hlsl:CSMain(cs)` | 8.43 | 4.42 | 1.91× faster | 54.2 | 6.43× slower | 141 | 16.7× slower |
| `types/byte_address_aggregates.hlsl:CSMain(cs)` | 10.1 | 4.04 | 2.49× faster | 48.6 | 4.84× slower | 122 | 12.1× slower |
| `types/byte_address_atomic64_minmax.hlsl:CSMain(cs)` | 6.94 | 2.88 | 2.41× faster | 47.2 | 6.80× slower | 111 | 15.9× slower |
| `types/byte_address_struct.hlsl:CSMain(cs)` | 9.00 | 3.37 | 2.67× faster | 48.2 | 5.36× slower | 120 | 13.4× slower |
| `types/byte_address_wide.hlsl:CSMain(cs)` | 7.76 | 2.95 | 2.63× faster | 47.5 | 6.11× slower | 116 | 15.0× slower |
| `types/double_math.hlsl:CSMain(cs)` | 8.95 | 4.17 | 2.15× faster | 51.5 | 5.76× slower | 131 | 14.6× slower |
| `types/half_math.hlsl:CSMain(cs)[ONESHADER_16BIT=1]` | 8.88 | 4.17 | 2.13× faster | 54.4 | 6.13× slower | 138 | 15.5× slower |
| `types/int16.hlsl:CSMain(cs)[ONESHADER_16BIT=1]` | 10.9 | 3.87 | 2.81× faster | 54.7 | 5.03× slower | 130 | 12.0× slower |
| `types/int64.hlsl:CSMain(cs)` | 10.8 | 4.44 | 2.44× faster | 54.0 | 4.99× slower | 134 | 12.4× slower |
| `types/int64_atomic.hlsl:CSMain(cs)` | 7.39 | 3.21 | 2.30× faster | 48.4 | 6.54× slower | 122 | 16.5× slower |
| `types/matrices_int_bool.hlsl:CSMain(cs)` | 14.3 | 4.13 | 3.47× faster | 55.1 | 3.84× slower | 136 | 9.51× slower |
| `types/matrix_shapes.hlsl:CSMain(cs)` | 12.8 | 6.10 | 2.09× faster | 54.6 | 4.28× slower | 143 | 11.2× slower |
| `types/min_precision.hlsl:CSMain(cs)` | 7.86 | 3.60 | 2.18× faster | 52.7 | 6.70× slower | 129 | 16.4× slower |
<!-- end:process-cold -->

## Output size

SPIR-V words (a word is 4 bytes) for the same entry points, from the NativeAOT build (the other two builds write identical bytes). "Without debug names" is the same compile with `KeepNames = false`. DXC is run with its defaults, which emit no names.

<!-- begin:size -->
| Entry point | DXC words | OneShader words | OneShader vs DXC | Without debug names | vs DXC |
|---|--:|--:|--:|--:|--:|
| `2d/blit.hlsl:PSMain(ps)` | 193 | 192 | -0.5% | 155 | -19.7% |
| `2d/blit.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `2d/blur.hlsl:PSMain(ps)` | 526 | 565 | +7.4% | 488 | -7.2% |
| `2d/blur.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `2d/color_grade.hlsl:PSMain(ps)` | 651 | 678 | +4.1% | 596 | -8.4% |
| `2d/color_grade.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `2d/msdf_text.hlsl:PSMain(ps)` | 650 | 676 | +4.0% | 594 | -8.6% |
| `2d/msdf_text.hlsl:VSMain(vs)` | 237 | 246 | +3.8% | 194 | -18.1% |
| `2d/quad_ops.hlsl:PSMain(ps)` | 413 | 396 | -4.1% | 369 | -10.7% |
| `2d/quad_ops.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `2d/renderer/quad.hlsl:PSBlur(ps)` | 466 | 496 | +6.4% | 442 | -5.2% |
| `2d/renderer/quad.hlsl:PSGrade(ps)` | 680 | 673 | -1.0% | 618 | -9.1% |
| `2d/renderer/quad.hlsl:PSSprite(ps)` | 221 | 214 | -3.2% | 174 | -21.3% |
| `2d/renderer/quad.hlsl:VSMain(vs)` | 635 | 659 | +3.8% | 575 | -9.4% |
| `2d/renderer/tile.hlsl:PSFlat(ps)` | 292 | 282 | -3.4% | 242 | -17.1% |
| `2d/renderer/tile.hlsl:PSIds(ps)` | 622 | 599 | -3.7% | 529 | -15.0% |
| `2d/renderer/tile.hlsl:VSMain(vs)` | 680 | 703 | +3.4% | 607 | -10.7% |
| `2d/renderer/ui.hlsl:PSMain(ps)` | 2961 | 2770 | -6.5% | 2641 | -10.8% |
| `2d/renderer/ui.hlsl:VSMain(vs)` | 846 | 838 | -0.9% | 690 | -18.4% |
| `2d/sdf_text.hlsl:PSMain(ps)` | 555 | 581 | +4.7% | 498 | -10.3% |
| `2d/sdf_text.hlsl:VSMain(vs)` | 237 | 246 | +3.8% | 194 | -18.1% |
| `2d/spec_const_pixel.hlsl:PSMain(ps)` | 266 | 294 | +10.5% | 251 | -5.6% |
| `2d/spec_const_pixel.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `2d/sprite.hlsl:PSMain(ps)` | 265 | 267 | +0.8% | 223 | -15.8% |
| `2d/sprite.hlsl:VSMain(vs)` | 278 | 287 | +3.2% | 223 | -19.8% |
| `2d/tilemap.hlsl:PSMain(ps)` | 347 | 359 | +3.5% | 311 | -10.4% |
| `2d/tilemap.hlsl:VSMain(vs)` | 517 | 549 | +6.2% | 454 | -12.2% |
| `2d/ui_rect.hlsl:PSMain(ps)` | 1076 | 1118 | +3.9% | 947 | -12.0% |
| `2d/ui_rect.hlsl:VSMain(vs)` | 612 | 747 | +22.1% | 554 | -9.5% |
| `3d/bloom_downsample.hlsl:PSMain(ps)` | 1621 | 1746 | +7.7% | 1672 | +3.1% |
| `3d/bloom_downsample.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `3d/bloom_upsample.hlsl:PSMain(ps)` | 815 | 853 | +4.7% | 779 | -4.4% |
| `3d/bloom_upsample.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `3d/clustered_lights.hlsl:PSMain(ps)` | 1608 | 1720 | +7.0% | 1462 | -9.1% |
| `3d/clustered_lights.hlsl:VSMain(vs)` | 456 | 470 | +3.1% | 333 | -27.0% |
| `3d/ibl.hlsl:PSMain(ps)` | 827 | 853 | +3.1% | 710 | -14.1% |
| `3d/ibl.hlsl:PSSky(ps)` | 543 | 553 | +1.8% | 432 | -20.4% |
| `3d/ibl.hlsl:VSMain(vs)` | 382 | 396 | +3.7% | 270 | -29.3% |
| `3d/ibl.hlsl:VSSky(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `3d/pbr_forward.hlsl:PSMain(ps)` | 1953 | 2215 | +13.4% | 1881 | -3.7% |
| `3d/pbr_forward.hlsl:VSMain(vs)` | 609 | 659 | +8.2% | 519 | -14.8% |
| `3d/push_lit.hlsl:PSMain(ps)` | 559 | 605 | +8.2% | 505 | -9.7% |
| `3d/push_lit.hlsl:VSMain(vs)` | 504 | 546 | +8.3% | 434 | -13.9% |
| `3d/shadow_cascades.hlsl:PSMain(ps)` | 1428 | 1168 | -18.2% | 1009 | -29.3% |
| `3d/shadow_cascades.hlsl:PSSpiral(ps)` | 1758 | 1385 | -21.2% | 1224 | -30.4% |
| `3d/shadow_cascades.hlsl:VSMain(vs)` | 442 | 456 | +3.2% | 332 | -24.9% |
| `3d/shadow_depth.hlsl:VSMain(vs)` | 348 | 380 | +9.2% | 301 | -13.5% |
| `3d/skinned.hlsl:PSMain(ps)` | 396 | 425 | +7.3% | 359 | -9.3% |
| `3d/skinned.hlsl:VSMain(vs)` | 728 | 1168 | +60.4% | 1055 | +44.9% |
| `3d/ssao.hlsl:PSMain(ps)` | 1066 | 1159 | +8.7% | 1040 | -2.4% |
| `3d/ssao.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `3d/stage_io.hlsl:PSMain(ps)` | 587 | 620 | +5.6% | 539 | -8.2% |
| `3d/stage_io.hlsl:VSMain(vs)` | 346 | 471 | +36.1% | 389 | +12.4% |
| `3d/tonemap.hlsl:PSMain(ps)` | 926 | 1017 | +9.8% | 922 | -0.4% |
| `3d/tonemap.hlsl:VSMain(vs)` | 187 | 202 | +8.0% | 178 | -4.8% |
| `compute/append_consume.hlsl:CSMain(cs)` | 588 | 634 | +7.8% | 503 | -14.5% |
| `compute/atomics_signed.hlsl:CSMain(cs)` | 1355 | 1404 | +3.6% | 1291 | -4.7% |
| `compute/cluster_build.hlsl:CSMain(cs)` | 897 | 974 | +8.6% | 861 | -4.0% |
| `compute/cull_instances.hlsl:CSMain(cs)` | 893 | 979 | +9.6% | 804 | -10.0% |
| `compute/depth_bounds.hlsl:CSMain(cs)` | 631 | 633 | +0.3% | 553 | -12.4% |
| `compute/dot4_packed.hlsl:Dot4(cs)` | 392 | 420 | +7.1% | 350 | -10.7% |
| `compute/float_extremes.hlsl:CSMain(cs)` | 549 | 591 | +7.7% | 521 | -5.1% |
| `compute/frac_tanh_edges.hlsl:CSMain(cs)` | 251 | 278 | +10.8% | 229 | -8.8% |
| `compute/group_return_barrier.hlsl:CSMain(cs)` | 394 | 425 | +7.9% | 362 | -8.1% |
| `compute/histogram.hlsl:CSMain(cs)` | 478 | 514 | +7.5% | 425 | -11.1% |
| `compute/ibl_prefilter.hlsl:CSMain(cs)` | 1249 | 1245 | -0.3% | 1158 | -7.3% |
| `compute/image_filter.hlsl:CSMain(cs)` | 706 | 750 | +6.2% | 709 | +0.4% |
| `compute/light_cull.hlsl:CSMain(cs)` | 808 | 923 | +14.2% | 697 | -13.7% |
| `compute/load_offset.hlsl:CSMain(cs)` | 320 | 316 | -1.2% | 281 | -12.2% |
| `compute/particles.hlsl:CSMain(cs)` | 808 | 910 | +12.6% | 753 | -6.8% |
| `compute/prefix_sum.hlsl:CSMain(cs)` | 451 | 475 | +5.3% | 398 | -11.8% |
| `compute/push_kernel.hlsl:CSMain(cs)` | 528 | 598 | +13.3% | 504 | -4.5% |
| `compute/rem_negative.hlsl:CSMain(cs)` | 462 | 501 | +8.4% | 445 | -3.7% |
| `compute/shared_rw_entries.hlsl:Sum(cs)` | 222 | 236 | +6.3% | 189 | -14.9% |
| `compute/spec_const_compute.hlsl:CSMain(cs)` | 446 | 499 | +11.9% | 414 | -7.2% |
| `compute/stage_layouts.hlsl:CSMain(cs)` | 858 | 910 | +6.1% | 789 | -8.0% |
| `compute/wave_ballot.hlsl:CSMain(cs)` | 954 | 1115 | +16.9% | 1001 | +4.9% |
| `compute/wave_reduce.hlsl:CSMain(cs)` | 1554 | 1660 | +6.8% | 1542 | -0.8% |
| `compute/wave_scan_compact.hlsl:CSMain(cs)` | 696 | 768 | +10.3% | 657 | -5.6% |
| `lang/bindless_buffers.hlsl:CSMain(cs)` | 639 | 755 | +18.2% | 643 | +0.6% |
| `lang/bindless_heap.hlsl:CSMain(cs)` | 804 | 894 | +11.2% | 725 | -9.8% |
| `lang/bindless_textures.hlsl:PSMain(ps)` | 394 | 412 | +4.6% | 372 | -5.6% |
| `lang/bindless_textures.hlsl:VSMain(vs)` | 311 | 317 | +1.9% | 281 | -9.6% |
| `lang/bit_fields.hlsl:CSMain(cs)` | 728 | 997 | +37.0% | 882 | +21.2% |
| `lang/continue_unrolled.hlsl:Main(cs)` | 325 | 347 | +6.8% | 300 | -7.7% |
| `lang/declaration_forms.hlsl:CSMain(cs)` | 464 | 627 | +35.1% | 574 | +23.7% |
| `lang/inheritance.hlsl:CSMain(cs)` | 406 | 486 | +19.7% | 379 | -6.7% |
| `lang/loop_exits.hlsl:CSMain(cs)` | 3003 | 3601 | +19.9% | 3255 | +8.4% |
| `lang/members.hlsl:CSMain(cs)` | 487 | 609 | +25.1% | 525 | +7.8% |
| `lang/operators.hlsl:CSMain(cs)` | 207 | 234 | +13.0% | 203 | -1.9% |
| `lang/precise_math.hlsl:CSMain(cs)` | 413 | 471 | +14.0% | 414 | +0.2% |
| `lang/resource_arrays.hlsl:CSMain(cs)` | 806 | 863 | +7.1% | 783 | -2.9% |
| `lang/resource_locals.hlsl:CSMain(cs)` | 551 | 609 | +10.5% | 540 | -2.0% |
| `lang/sizeof_static.hlsl:CSMain(cs)` | 233 | 443 | +90.1% | 399 | +71.2% |
| `lang/statics_and_literals.hlsl:CSMain(cs)` | 556 | 677 | +21.8% | 561 | +0.9% |
| `lang/switch_flow.hlsl:CSMain(cs)` | 809 | 897 | +10.9% | 787 | -2.7% |
| `lang/tbuffer.hlsl:CSMain(cs)` | 572 | 615 | +7.5% | 536 | -6.3% |
| `lang/templates.hlsl:CSMain(cs)` | 631 | 709 | +12.4% | 649 | +2.9% |
| `types/byte_address_aggregates.hlsl:CSMain(cs)` | 1608 | 2701 | +68.0% | 2648 | +64.7% |
| `types/byte_address_atomic64_minmax.hlsl:CSMain(cs)` | 284 | 349 | +22.9% | 301 | +6.0% |
| `types/byte_address_struct.hlsl:CSMain(cs)` | 668 | 832 | +24.6% | 785 | +17.5% |
| `types/byte_address_wide.hlsl:CSMain(cs)` | 638 | 732 | +14.7% | 685 | +7.4% |
| `types/double_math.hlsl:CSMain(cs)` | 1249 | 1298 | +3.9% | 1132 | -9.4% |
| `types/half_math.hlsl:CSMain(cs)[ONESHADER_16BIT=1]` | 1144 | 1254 | +9.6% | 1069 | -6.6% |
| `types/int16.hlsl:CSMain(cs)[ONESHADER_16BIT=1]` | 1119 | 1177 | +5.2% | 997 | -10.9% |
| `types/int64.hlsl:CSMain(cs)` | 1653 | 1758 | +6.4% | 1540 | -6.8% |
| `types/int64_atomic.hlsl:CSMain(cs)` | 347 | 352 | +1.4% | 293 | -15.6% |
| `types/matrices_int_bool.hlsl:CSMain(cs)` | 1090 | 1639 | +50.4% | 1538 | +41.1% |
| `types/matrix_shapes.hlsl:CSMain(cs)` | 2825 | 3658 | +29.5% | 3336 | +18.1% |
| `types/min_precision.hlsl:CSMain(cs)` | 831 | 940 | +13.1% | 775 | -6.7% |
| **All 110 entry points** | **76283** | **84331** | **+10.6%** | **73859** | **-3.2%** |
<!-- end:size -->

## Method

- **Entry points.** Every (file, entry point, stage) that the execution-parity cases in `corpus/cases/*.case` compile, without duplicates, less the two DXC cannot compile (`compute/resource_select.hlsl`: "casting to type 'StructuredBuffer<unsigned int>' unimplemented"; `types/byte_address_atomic64.hlsl`: "intrinsic 'InterlockedAdd64' method unimplemented"): 110 entry points in 79 files (81 file and define combinations in the in-process benchmark, which also times the two) (a file's entry points are compiled together in the in-process benchmark and one per process in the process benchmark). Includes and the cases' preprocessor definitions are passed to both compilers, and a case that turns 16-bit types on (`ONESHADER_16BIT`) compiles with them on in both.
- **DXC.** The released Linux x64 binary v1.9.2609 (`libdxcompiler` 1.9.2609.5), pinned with its checksum in `tools/oracles.env`, run as `dxc -spirv -fspv-target-env=vulkan1.2 -HV 2021 -T <vs|ps|cs>_6_x -E <entry> -I <dir> -Fo <out> <file>`; no optimization flags (so its default). The shader model is 6.0, or the lowest the file needs, as the parity tests choose it: 6.6 for descriptor heaps, 6.4 for packed 8-bit dot products, 6.2 with `-enable-16bit-types` for 16-bit types. It is used only as a black-box binary.
- **OneShader.** `bench/OneShader.Bench.Cli` (`oshc`): `ShaderCompiler.CompileFile` with one entry point, SPIR-V, default options (optimizer on, debug names kept), writes the blob. Published three ways: `dotnet publish -r linux-x64 -p:PublishAot=true`; `--self-contained false -p:PublishReadyToRun=true`; and `--self-contained false` (JIT, with the runtime's default tiered compilation). The framework-dependent builds run through their `oshc` launcher on the machine's .NET runtime.
- **Process timing.** The driver creates the process, waits for it to exit and takes the elapsed time on a monotonic clock; standard output and error are captured and discarded. Warm rounds run the tools interleaved (DXC, then each OneShader build) for each entry point, so a drift in machine speed affects all of them alike. Each round visits all 110 entry points; there are 10 rounds.
- **In-process timing.** BenchmarkDotNet as described above. The in-process toolchain is used because the repository's build output layout does not suit BenchmarkDotNet's generated projects; the compiler runs in the benchmark's own process.
- **Size.** Bytes written by each compiler on the cold pass, divided by 4.
- **Reproduce.** `bench/run.sh` (optionally `--warm N`, `--skip-inproc`, `--skip-process`, `--out DIR`) builds, publishes the three builds, fetches the pinned DXC with `tools/fetch-oracles.sh`, runs both benchmarks, writes `bench/results/` and regenerates the tables on this page and the charts in `docs/img/`. It needs the .NET SDK from `global.json`, Python 3, and a C toolchain with zlib for NativeAOT. `bench/OneShader.Bench list` prints the entry points.

### Machine and load

- **Hardware and software.** AMD Ryzen 9 7950X3D (16 cores, 32 logical), 125 GiB RAM, Ubuntu 26.04, .NET SDK 10.0.403 with runtime 10.0.15, DXC v1.9.2609, BenchmarkDotNet 0.15.8. Default runtime settings (no AVX-512 switches, tiered compilation on, workstation non-concurrent GC in the benchmark process).
- **A shared, busy machine.** Other work ran on the machine during the run. Load averages (1 minute) were sampled every 5 seconds by the benchmark itself: 11.3 at the start of the process timing and 8.1 to 13.2 during it (57 samples); 10.2 at the start of the in-process benchmark and 6.5 to 15.7 during it (195 samples). The machine has 32 logical CPUs and each measurement runs one process or one thread at a time, so the load costs some cores but leaves the measured one mostly free; it shows as a wider spread between repeated runs (below). Tools are interleaved within each round, so a slowdown hits DXC and OneShader alike.
- **One run.** The published numbers are from a single full run (2026-12-11). The spread between repeated warm runs is shown in the process table: a NativeAOT process lasts about 4 ms, so its slowest run is typically 1.3× its entry point's median (at most 6.9×), while DXC's slowest run is typically 1.35× its median (at most 3.3×). The ratios use medians. In-process results are kept as BenchmarkDotNet's `*-report-full.json` in `bench/results/inproc/`, with the file list per target (`params-*.tsv`).
- **Not measured.** Memory use of either compiler (the NativeAOT binary is 3.5 MB; DXC is a 0.76 MB launcher plus a 31.8 MB compiler library); Windows or macOS; ARM64; multi-threaded or batch compiles (DXC and OneShader are each run one entry point at a time); compile time against other shader compilers.
