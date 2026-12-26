<p align="center">
  <img src="assets/banner.svg" alt=".CURE: Build Better. Ship Smaller." width="100%">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/status-experimental-orange" alt="Status: experimental">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-0f766e" alt="License: MIT"></a>
</p>

<p align="center">
  <a href="README.md">English</a> · <b>Bahasa Indonesia</b> · <a href="https://github.com/yozawiratama/dotcure-docs">Dokumentasi</a>
</p>

**DotCure (.CURE) adalah satu perintah, `cure`, di atas .NET SDK resmi.** Ia membuat proyek, menulis sambungan
yang biasanya terlupa, memeriksanya saat build, lalu menerbitkan program native kecil yang jalan di mesin
tanpa .NET.

Ini satu API yang lengkap:

```csharp
var app = CureApp.Build(args);

app.MapGet("/", () => Greeting.For("Hello"));

await app.RunAsync();
```

Ini tetap C# dan ASP.NET Core biasa. Bukan bahasa baru, bukan runtime baru, bukan fork.

> [!NOTE]
> Versi 0.1 masih eksperimen. Sudah siap dicoba, belum untuk menjalankan bisnismu.

## Kenapa

- **Mudah dibuat.** `cure generate` menaruh berkas di tempatnya. Kamu tidak pernah menyunting daftar pendaftaran.
- **Sederhana dibaca.** Yang ditambahkan Cure ada di satu folder `cure/`: berkas C# dan MSBuild yang bisa kamu
  buka, ditambah analyzer-nya. Perintah `dotnet` biasa tetap bekerja.
- **Ketat saat di-build.** Service yang hilang atau umur service yang salah menghentikan build, bukan
  mengejutkanmu di produksi. Thread yang terblokir juga ditandai, dan profil ketat menjadikannya error.
- **Jujur saat dirilis.** NativeAOT didahulukan. Kalau kodemu belum siap, publish gagal dan menyebut
  sebabnya. Modenya tidak pernah diganti diam-diam.

## Pasang

Yang dibutuhkan: **Git**, **[.NET SDK 10](https://dotnet.microsoft.com/download/dotnet/10.0)**, dan linker
C++ khusus untuk publish native:

| Sistem | Untuk `cure publish` |
|---|---|
| Windows x64 | Visual Studio atau Build Tools-nya, dengan *Desktop development with C++* |
| Linux x64 (teruji di Ubuntu 24.04) | `sudo apt install clang zlib1g-dev` |

Cure belum ada di nuget.org, jadi paketnya dibangun dari repo ini. Jalankan tiga perintah berikut di folder
tempat kamu menyimpan proyek.

**Windows** (PowerShell)

```powershell
git clone https://github.com/yozawiratama/dotcure
powershell -ExecutionPolicy Bypass -File dotcure\eng\pack.ps1
dotnet tool install --global dotcure --source .\dotcure\artifacts\feed
```

**Linux** (bash)

```bash
git clone https://github.com/yozawiratama/dotcure
bash dotcure/eng/pack.sh
dotnet tool install --global dotcure --source ./dotcure/artifacts/feed
```

Buka terminal baru, lalu periksa mesinmu:

```
cure --version
cure doctor
```

<details>
<summary><code>cure</code> tidak ditemukan, atau muncul pesan bahwa .NET harus dipasang</summary>

- Tool global ada di `%USERPROFILE%\.dotnet\tools` (Windows) atau `~/.dotnet/tools` (Linux). Folder itu
  harus ada di `PATH`. Di Linux: `export PATH="$PATH:$HOME/.dotnet/tools"`.
- Kalau SDK di Linux kamu pasang di folder sendiri, sebutkan tempatnya:
  `export DOTNET_ROOT="$HOME/.dotnet"`.

</details>

<details>
<summary>Kamu sudah memasangnya dengan nama lama, <code>dotnet-cure</code></summary>

Kedua paket memberi perintah `cure`, jadi lepas yang lama sebelum memasang `dotcure`:

```
dotnet tool uninstall --global dotnet-cure
```

Proyekmu tetap jalan; tidak ada yang perlu diubah di dalamnya.

</details>

## Tulis fitur pertamamu

Buat proyeknya di samping `dotcure`, bukan di dalamnya:

```
cure new api Shop
cd Shop
cure generate feature Todo
```

Sekarang ada folder `Todo/` berisi tiga berkas kecil. Ubah menjadi milikmu.

`Todo/Todo.cs`

```csharp
namespace Shop;

public record Todo(int Id, string Title);

public record NewTodo(string Title);
```

`Todo/TodoService.cs`

```csharp
using System.Collections.Concurrent;

namespace Shop;

[Service(ServiceLifetime.Singleton)]
public sealed class TodoService
{
    private readonly ConcurrentDictionary<int, Todo> _items = new();
    private int _lastId;

    public IEnumerable<Todo> All() => _items.Values.OrderBy(todo => todo.Id);

    public Todo Add(string title)
    {
        var todo = new Todo(Interlocked.Increment(ref _lastId), title);
        _items[todo.Id] = todo;
        return todo;
    }
}
```

`Todo/TodoEndpoints.cs`

```csharp
namespace Shop;

[Endpoints]
public static class TodoEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/todo", (TodoService todos) => todos.All());
        app.MapPost("/todo", (NewTodo input, TodoService todos) => todos.Add(input.Title));
    }
}
```

Jalankan:

```
cure dev
```

Lalu di terminal kedua:

```powershell
# PowerShell
Invoke-RestMethod http://localhost:5000/todo -Method Post -ContentType application/json -Body '{"title":"Try Cure"}'
```

```bash
# bash
curl -X POST http://localhost:5000/todo -H 'Content-Type: application/json' -d '{"title":"Try Cure"}'
```

Buka <http://localhost:5000/todo>, datamu sudah ada di sana:

```json
[{"id":1,"title":"Try Cure"}]
```

Kamu tidak menyentuh `Program.cs`, tidak mendaftarkan service, dan tidak menulis konteks JSON. Build yang
mengerjakannya, dalam kode yang bisa kamu buka dan baca.

**Sekarang coba rusak.** Hapus baris `[Service(...)]`, lalu jalankan `cure build`. Build menyebut apa yang
hilang dan cara memperbaikinya.

## Terbitkan

```
cure publish --target win-x64      # di Windows
cure publish --target linux-x64    # di Linux
```

Hasilnya program native, manifest berisi kebutuhannya, dan laporan ukuran. Mesin yang menjalankannya tidak
perlu .NET. Mesin Linux tetap perlu libicu dan OpenSSL, dan manifest menyebutkannya.

| API contoh, tanpa simbol debug | Ukuran |
|---|---|
| NativeAOT, bawaan | 10,7 MB di Windows, 12,3 MB di Linux |
| Self-contained, kecil sejak bawaan | 13,2 MB di Windows, 14,8 MB di Linux |
| Self-contained dari `dotnet publish` biasa | sekitar 105 MB |

Kode yang tidak terjangkau tidak ikut ke program. Kode yang tidak berguna malah tidak sampai sejauh itu:
variabel, `using`, atau metode privat yang tidak dipakai jadi peringatan selagi kamu bekerja, dan menghentikan
`cure publish`. Self-contained adalah jalan keluar bila ada pustaka yang tidak bisa jalan sebagai NativeAOT.

Simbol debug ditulis di sampingnya sebagai berkas terpisah yang lebih besar. Berkas itu tidak perlu ikut dikirim.

## Isinya

| Perintah | Gunanya |
|---|---|
| `cure new api\|worker\|console` | Proyek yang langsung bisa di-build, dites, dan diterbitkan |
| `cure new api <Nama> --web svelte\|react` | API yang sama dengan front end dalam satu program, plus klien bertipe dari C#-mu |
| `cure generate` (`cure g`) | Model, service, endpoint, atau satu fitur utuh, di tempatnya |
| `cure map` | Isi program, dan siapa memakai siapa |
| `cure dev` · `build` · `test` | Kerja harian; di `cure dev`, `r` memulai ulang dan `q` keluar |
| `cure add` · `cure list` | Paket NuGet dengan nama pendek |
| `cure publish` · `cure smoke` | Build native dengan gerbang, lalu uji hasilnya |
| `cure upgrade` | Folder `cure/` terbaru untuk proyek lama; yang lama disimpan |
| `cure doctor` · `cure diagnostics` | Yang kurang di mesinmu; yang ditemukan aturan ketat |

`cure help <perintah>` menjelaskan masing-masing. Untuk pesan berbahasa Indonesia, setel `CURE_LANG=id`.

## Perbandingan

HTTP di satu mesin Windows: 64 koneksi, 10 detik, median tiga kali jalan. Selisih antar-jalan 19–34%, jadi
abaikan perbedaan kecil.

| | Permintaan/detik | Memori | Ukuran |
|---|---:|---:|---:|
| Rust | 39.449 | 9,4 MB | 0,95 MB |
| **Cure, NativeAOT** | **28.794** | **28,4 MB** | **10,7 MB** |
| .NET, JIT | 25.939 | 57,2 MB | 105,5 MB |
| Go | 19.362 | 20,7 MB | 5,81 MB |

Kecepatan dan memori diukur dengan `--opt balanced` (12,5 MB). Ukurannya milik bawaan sekarang; dua jenis
permintaan yang diukur dengan keduanya punya median yang berselisih paling besar 3%.

Rust menang di ketiganya, dan Go lebih kecil. Yang ditunjukkan Cure: kamu bisa tetap di C#, memakai sekitar
separuh memori .NET biasa, dan mengirim sekitar sepersepuluh ukurannya. Programnya ada di
[`benchmarks/`](benchmarks).

## Yang belum ada

- **macOS, Alpine (musl), dan Linux arm64** belum didukung.
- **nuget.org:** belum ada paketnya; pasang dari sumber seperti di atas.
- **Mobile, game, dan WebAssembly:** belum dicoba sama sekali.
- **Pemeriksaan independen:** belum ada. Semua tes dijalankan pembuatnya sendiri, di satu mesin Windows dan
  Ubuntu di dalam WSL-nya.

## Belajar lebih jauh

[Dokumentasinya](https://github.com/yozawiratama/dotcure-docs) berisi tutorial langkah demi langkah dalam bahasa
Inggris dan Indonesia: API yang lebih besar, front end, alat baris perintah, layanan latar, dan publish.

## Mengerjakan Cure sendiri

Bagian ini perlu SDK **10.0.405 atau lebih baru** (lihat `global.json`).

```
dotnet build Cure.slnx
dotnet test tests/Cure.Tests/Cure.Tests.csproj
```

| Folder | Isi |
|---|---|
| `src/` | CLI, mesin publish, analyzer, generator, dan pustaka `Cure.*` yang opsional |
| `eng/build` | Berkas yang diterima setiap proyek di folder `cure/` |
| `templates/`, `samples/` | Templat proyek dan aplikasi acuan |
| `tests/`, `eng/e2e*` | Tes unit dan skrip ujung-ke-ujung untuk Windows dan Linux |
| `editors/vscode` | Extension VS Code: segar setiap menyimpan, perbaikan sekali klik, panel arsitektur |

Ada yang rusak atau membingungkan? [Buka issue](https://github.com/yozawiratama/dotcure/issues) dengan
perintah yang kamu jalankan dan keluarannya.

## Lisensi

[MIT](LICENSE)
