# Kitopia Benchmarks

BenchmarkDotNet micro-benchmarks for CPU/memory hot paths. Interactive hardware and latency probes live separately in `tests/Kitopia.Diagnostics/`.

## Run

Run in Release mode from the repository root:

```powershell
dotnet run --project tests/Kitopia.Benchmarks/Kitopia.Benchmarks.csproj -c Release -- --list flat
dotnet run --project tests/Kitopia.Benchmarks/Kitopia.Benchmarks.csproj -c Release -- --filter *DocumentTextExtractorBenchmark*
dotnet run --project tests/Kitopia.Benchmarks/Kitopia.Benchmarks.csproj -c Release -- --filter *ImageSignatureBenchmark*
dotnet run --project tests/Kitopia.Benchmarks/Kitopia.Benchmarks.csproj -c Release -- --filter *OcrPreprocessingBenchmark*
dotnet run --project tests/Kitopia.Benchmarks/Kitopia.Benchmarks.csproj -c Release -- --filter *OcrDnnPreprocessingBenchmark*
```
