# Building from source

```sh
dotnet build
dotnet test
```

Build output goes to the directory named by `ONESHADER_ARTIFACTS` (or
`.artifacts` in the repository when it is unset). Tests that compare against
reference compilers use released binaries fetched by `tools/fetch-oracles.sh`;
versions are pinned in `tools/oracles.env`.

The benchmark numbers in [performance.md](performance.md) are
reproduced with `bench/run.sh`; the fuzzing setup is in
[fuzz/README.md](../fuzz/README.md).
