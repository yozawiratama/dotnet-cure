# .NET Cure untuk VS Code (eksperimental)

Extension tipis di atas CLI `cure`. Semua kerja dilakukan CLI; extension memanggilnya, menaruh
diagnostiknya di panel Problems, dan menampilkan manifest publish.

## Prasyarat

`cure` terpasang dan ada di PATH (`cure --version`). Kalau tidak, isi setelan `cure.path` dengan
jalur lengkapnya.

## Yang tersedia

| Di mana | Apa |
|---|---|
| Command Palette, awalan `Cure:` | Proyek baru, Build, Test, Dev, Diagnostics, Publish, Smoke, Doctor |
| Status bar kiri | Proyek, target (RID), dan mode. Klik untuk mengganti target |
| Panel Problems | Temuan `CURE*`, `LAI*`, `IL*`, `CS*`, `CA*` dari keluaran `cure`, bisa diklik ke barisnya |
| Explorer, klik kanan `cure-publish.json` | Tampilkan laporan publish |
| Berkas `.cs` | Snippet `cure-taskscope`, `cure-taskscope-opsi`, `cure-channel`, `cure-buffer`, `cure-smoke` |
| Berkas `cure.json` | Pelengkapan dan keterangan kunci |

## Setelan

- `cure.path`: perintah atau jalur `cure`.
- `cure.target`: RID untuk publish. Kosong berarti ditanya.
- `cure.mode`: `native` (bawaan), `self-contained`, `framework-dependent`.
- `cure.allowFallback`: mati secara bawaan. Mode tidak pernah turun diam-diam.

## Batas

- Bukan pengganti C# Dev Kit: tidak ada IntelliSense, debug, atau navigasi kode dari extension ini.
- AutoImport belum terintegrasi dengan editor; perilakunya bersama C# Dev Kit belum diuji.
- Panel Problems terisi dari keluaran perintah terakhir, bukan analisis saat mengetik.

## Mengemas dan menguji

```
node --test test/logic.test.js
pwsh ../../eng/test-vscode.ps1 -Workspace <proyek Cure dengan Bad.cs>
npx @vscode/vsce package --no-dependencies
code --install-extension dotnet-cure-0.1.0.vsix
```