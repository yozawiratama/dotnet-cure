# .NET Cure 0.1 (eksperimental)

Lapisan beropini di atas .NET SDK resmi: satu CLI (`cure`), publish NativeAOT-dulu dengan gerbang yang
tidak pernah menurunkan mode diam-diam, laporan ukuran yang hanya berisi angka terukur, dan pustaka kecil
untuk konkurensi terstruktur dan buffer sewaan. Bukan runtime, bahasa, atau kompiler baru.

Nama "dotnet-cure" masih sementara. Status tiap persyaratan ada di `../docs/telusur.md`.

## Prasyarat

- .NET SDK 10.0.405 atau lebih baru (dipatok di `global.json`)
- Windows: Visual Studio dengan workload "Desktop development with C++" untuk NativeAOT `win-*`
- Linux: `clang` dan `zlib1g-dev` untuk NativeAOT `linux-*`

NativeAOT tidak bisa dikompilasi lintas OS. Dari Windows, target `linux-*` hanya bisa mode
self-contained; NativeAOT Linux dibangun di Linux/WSL/CI.

## Mulai

```powershell
dotnet build Cure.slnx
```

```powershell
dotnet test tests/Cure.Tests/Cure.Tests.csproj --blame-hang-timeout 60s
```

```powershell
pwsh eng/e2e.ps1
```

CLI hasil build: `src/Cure.Cli/bin/Debug/net10.0/cure.exe`.

## Perintah

| Perintah | Guna |
|---|---|
| `cure new api\|worker\|console <Nama> [--autoimport]` | proyek baru yang langsung bisa dibangun |
| `cure dev` / `build` / `test` | meneruskan ke `dotnet watch` / `build` / `test` |
| `cure generate <jenis> <nama>` | buat berkas fitur di tempatnya; build yang mendaftarkan dan memeriksanya (singkat: `cure g`) |
| `cure upgrade` | beri proyek lama folder `cure/` versi ini; yang lama disimpan di `artifacts/` |
| `cure publish --target <rid>` | publish NativeAOT, manifest `cure-publish.json`, laporan ukuran |
| `cure smoke --publish-dir <dir>` | menjalankan artefak di lingkungan tanpa .NET |
| `cure doctor` | memeriksa SDK, toolchain, WSL, Docker |
| `cure diagnostics`, `cure benchmark` | ringkasan temuan build; menjalankan proyek benchmark |

Sumbu publish (lihat `../docs/adr/0002-empat-sumbu-publish.md`): `--mode`, `--quality`, `--opt`,
`--package`, plus `--allow-fallback self-contained`, `--ready-to-run`, `--trim`, `--save-baseline`.

## Isi

| Folder | Isi |
|---|---|
| `src/Cure.Cli`, `Cure.Core`, `Cure.Publish`, `Cure.SizeOptimization` | CLI dan mesin publish |
| `src/Cure.Async` | `TaskScope`, `CureChannel` |
| `src/Cure.Memory` | `MemoryBuffer<T>` |
| `src/Cure.Hosting`, `Cure.AspNetCore`, `Cure.Diagnostics` | default host, health endpoint, metrik |
| `src/Cure.Analyzers`, `Cure.Generators` | CURE1001–CURE3001, generator `CureBuildInfo` |
| `src/Cure.AutoImport` | resolver impor pra-kompilasi (opt-in) |
| `eng/build` | `Cure.Quality.props`, `Cure.AutoImport.targets`, profil mutu |
| `templates`, `samples`, `benchmarks`, `tests` | templat proyek, aplikasi acuan, pembanding, tes |

Semua pustaka `Cure.*` opsional: templat hasil `cure new` tidak bergantung pada satu pun.
