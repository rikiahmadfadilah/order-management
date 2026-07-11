# Order Management API

Prototype REST API Order Management dengan ASP.NET Core 8 + PostgreSQL, dengan fokus utama pada **idempotency** dan **concurrency handling**.

## Cara Menjalankan

Prasyarat: .NET 8 SDK.

`src/OrderManagement.Api/appsettings.json` sudah berisi `ConnectionStrings:Default` ke instance PostgreSQL cloud (Aiven free tier) yang live, jadi `dotnet run` dan `dotnet test` bisa langsung jalan tanpa setup tambahan — tidak butuh Docker. Schema (`db/*.sql`) diterapkan otomatis oleh `ApiFixture` sebelum test berjalan (idempotent, aman dijalankan berulang).

```bash
# 1. Jalankan API
dotnet run --project src/OrderManagement.Api
# Swagger UI: http://localhost:5000/swagger

# 2. Jalankan test
dotnet test
```
Contoh request:

```bash
# Create order (Idempotency-Key WAJIB)
curl -X POST http://localhost:5000/api/orders \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: demo-key-001" \
  -d '{
    "customerId": "cust-001",
    "shippingAddress": "Jl. Contoh Riki No. 1, Bandung",
    "items": [
      { "productId": "11111111-1111-1111-1111-111111111111", "quantity": 2 }
    ]
  }'

# Update status
curl -X PATCH http://localhost:5000/api/orders/{id}/status \
  -H "Content-Type: application/json" \
  -d '{ "status": "Confirmed" }'

# Cancel
curl -X POST http://localhost:5000/api/orders/{id}/cancel
```

## Endpoint

| Method | Path | Deskripsi |
|---|---|---|
| POST | `/api/orders` | Create order (header `Idempotency-Key` wajib). 201 saat pertama, 200 saat replay. |
| GET | `/api/orders/{id}` | Detail order. |
| GET | `/api/orders?status=&customerId=&from=&to=&page=&pageSize=` | List + filter + pagination. |
| PATCH | `/api/orders/{id}/status` | Update status (transisi divalidasi). |
| POST | `/api/orders/{id}/cancel` | Cancel (Pending/Confirmed saja, stock dikembalikan). |
| GET | `/api/products` | List semua produk. |
| GET | `/api/products/{id}` | Detail produk. |
| POST | `/api/products` | Create produk. |
| PUT | `/api/products/{id}` | Update produk. |
| DELETE | `/api/products/{id}` | Delete produk. 409 kalau masih direferensikan `order_items` (FK violation), bukan 500. |

Transisi status valid:
`Pending → Confirmed | Cancelled`, `Confirmed → Shipped | Cancelled`, `Shipped → Delivered`. `Delivered`/`Cancelled` terminal.

---

## 1. Pilihan Database: PostgreSQL

Alasan memilih PostgreSQL dibanding dua opsi lain:

1. **Concurrency adalah fokus utama tugas ini.** PostgreSQL punya MVCC yang matang dengan perilaku row-level locking yang terdefinisi jelas pada `READ COMMITTED`: conditional `UPDATE` yang bersaing akan diserialisasi oleh row lock, dan predikat `WHERE` dievaluasi ulang terhadap versi baris terbaru setelah lock didapat. Seluruh strategi concurrency di project ini dibangun di atas jaminan tersebut.
2. **`CHECK (stock_quantity >= 0)` sebagai jaring pengaman terakhir.** Apapun bug di application layer, database menolak stock minus. Requirement "stock tidak boleh pernah minus dalam kondisi apapun" dijamin dua lapis: logika atomic update + constraint.
3. **Unique constraint menyelesaikan idempotency race (Skenario C) di level database** — bukan dengan lock aplikasi yang tidak bekerja saat API berjalan multi-instance.
4. **Mudah dijalankan**: gratis, satu perintah `docker compose up`, tanpa lisensi.

Kenapa bukan yang lain:

- **SQLite** — single-writer; concurrent write di-serialize oleh file lock sehingga skenario concurrency tidak teruji secara representatif. Perilakunya juga berbeda dengan database produksi. Cocok hanya untuk prototipe non-konkuren.
- **SQL Server** — secara teknis sepenuhnya mampu (semua teknik di sini punya padanan T-SQL). Tidak dipilih karena lisensi berbayar dan setup lebih berat untuk reviewer. Kalau perusahaan sudah di ekosistem Microsoft/Azure, migrasi strateginya lurus (conditional update, unique constraint, dan CHECK constraint bekerja sama).

**Schema**: `db/001_init_schema.sql` (diterapkan otomatis oleh docker-compose dan oleh test fixture). Untuk prototype ini saya memakai plain SQL script agar schema — termasuk CHECK dan unique constraint yang menjadi bagian dari strategi concurrency — eksplisit dan mudah direview, bukan tersembunyi di balik EF migration yang digenerate.

---

## 2. Idempotency

**Strategi: header `Idempotency-Key` (wajib) + payload hash, ditegakkan oleh unique constraint database.**

Alur:

1. Client mengirim `Idempotency-Key` (mis. UUID yang digenerate sekali per "niat order" — dipertahankan saat retry/double-click). Header wajib, maksimal 100 karakter (400 kalau kosong/kepanjangan).
2. Server meng-insert key ke tabel `idempotency_keys` **di awal transaksi** create order, bersama SHA-256 hash payload.
3. Order dibuat, key di-update dengan `order_id`, transaksi commit.
4. Request duplikat → insert kena unique violation → server mengembalikan **order yang sama** dengan status 200 (bukan error), sehingga client yang retry karena timeout tetap mendapat hasil.
5. Key sama tapi payload berbeda → 409 (key disalahgunakan).
6. Kalau create gagal (mis. stock kurang), rollback ikut menghapus key → client boleh retry dengan key yang sama.

---

## 3. Concurrency Handling

Prinsip umum: **jangan pernah read-then-write untuk data yang diperebutkan**. Semua keputusan kritis (stock cukup? transisi valid?) dievaluasi atomik di dalam satu statement SQL, sehingga database yang menjadi wasit — bekerja benar walau API berjalan multi-instance, di mana lock/mutex level aplikasi tidak menolong.

### Skenario A — Concurrent Stock Deduction

```sql
UPDATE products
SET stock_quantity = stock_quantity - @qty
WHERE id = @productId AND stock_quantity >= @qty;
```

Pengecekan dan pengurangan terjadi dalam satu statement atomik. Saat dua request bersaing: request kedua menunggu row lock; setelah request pertama commit, predikat `stock_quantity >= @qty` dievaluasi ulang terhadap nilai baru → 0 baris ter-update → order ditolak 422 dan transaksi rollback. Dengan stock 15 dan dua order @10, tepat satu berhasil dan stock akhir 5.

Kenapa pendekatan ini dibanding alternatif:
- vs **optimistic locking (row version)**: butuh retry loop di aplikasi saat konflik; untuk operasi tambah/kurang murni, atomic update lebih sederhana dan tidak pernah perlu retry.
- vs **pessimistic `SELECT ... FOR UPDATE`**: bekerja juga, tapi dua round-trip dan lock dipegang lebih lama; atomic update mengunci hanya selama satu statement.

Untuk order multi-item: semua deduksi dalam satu transaksi, produk diproses **terurut ascending by productId** — pola urutan lock konsisten yang mencegah deadlock antar transaksi.

Lapisan terakhir: `CHECK (stock_quantity >= 0)` di schema.

### Skenario B — Concurrent Status Update

```sql
UPDATE orders
SET status = @target, updated_at = now()
WHERE id = @id AND status = ANY(@allowedFromStatuses);
```

Transisi state machine divalidasi di `WHERE` clause. Dua admin update bersamaan (Shipped vs Cancelled dari Confirmed): baris di-lock oleh yang pertama; yang kedua menunggu, lalu `WHERE` dievaluasi terhadap status baru → 0 baris → **409 Conflict** dengan pesan yang menyebut status saat ini (mis. "Invalid status transition from 'Cancelled' to 'Shipped'"). Tepat satu menang, yang kalah tahu kenapa.

Ini efektifnya optimistic concurrency dengan `status` itu sendiri sebagai "version" — cukup karena state machine-nya kecil dan setiap transisi mengubah status.

### Skenario C — Idempotent Create Under Race

Dua POST dengan key sama tiba sebelum salah satu commit:

1. Request 1 insert key (belum commit) → memegang lock di unique index.
2. Request 2 insert key yang sama → **diblokir PostgreSQL** menunggu nasib request 1.
3. Request 1 commit → request 2 mendapat unique violation → rollback → membaca record yang sudah commit → mengembalikan order yang sama (200).
4. (Kalau request 1 gagal/rollback → insert request 2 justru berhasil dan ia yang membuat order.)

Serialisasinya dilakukan database, tanpa lock aplikasi, tanpa retry loop, dan tetap benar pada deployment multi-instance.

---

## 4. Dua Race Condition Tambahan yang Diidentifikasi

**(1) Double stock restore pada concurrent cancel.**
Dua request cancel untuk order yang sama tiba bersamaan. Naif: keduanya membaca status `Pending`, keduanya meng-cancel, stock dikembalikan **dua kali** → inventory menggelembung diam-diam.
**Pencegahan:** restore stock berada dalam transaksi yang sama dengan conditional update `status → Cancelled`, dan hanya dieksekusi jika update itu affected = 1. Karena hanya satu cancel yang bisa menang (mekanisme Skenario B), restore dijamin berjalan tepat sekali. Diuji di test `TerminalStatus_CannotBeChanged`.

**(2) Deadlock antara create dan cancel yang menyentuh produk sama.**
Order A berisi produk {P1, P2}, order B berisi {P2, P1}. Kalau create A mengunci P1 lalu menunggu P2, sementara cancel B mengunci P2 lalu menunggu P1 → deadlock (PostgreSQL akan membunuh salah satu transaksi dengan error).
**Pencegahan:** semua operasi yang mengunci beberapa baris `products` (create deduction maupun cancel restore) memproses produk **terurut ascending by productId**, dan item duplikat dalam satu order digabung dulu. Urutan akuisisi lock yang global-konsisten menghilangkan siklus tunggu.

Bonus yang juga ditangani: **key sama + payload beda** → dideteksi via payload hash → 409 (test `IdempotencyKeyReuse_WithDifferentPayload_Returns409`); **TOCTOU validasi produk** — produk bisa dihapus antara validasi dan update, tapi karena update stock mensyaratkan `id = @productId` di `WHERE`, hasilnya 0 baris → order ditolak, bukan korup.

---

## 5. Validasi & Error Handling

Semua error memakai format yang sama:

```json
{
  "traceId": "a1b2c3...",
  "code": "unprocessable",
  "message": "Insufficient stock for product 1111...",
  "errors": null
}
```

`traceId` = correlation ID → bisa langsung dicari di log.

| Status | Kapan |
|---|---|
| 400 `validation_error` / `bad_request` | Body tidak valid, Idempotency-Key hilang, status tidak dikenal |
| 404 `not_found` | Order/produk tidak ada |
| 409 `conflict` | Transisi status invalid / kalah race, idempotency key disalahgunakan |
| 422 `unprocessable` | Stock tidak cukup, produk tidak ditemukan |
| 500 `internal_error` | Tak terduga — detail hanya di log, tidak bocor ke client |

Implementasi: `ExceptionHandlingMiddleware` (satu titik konversi exception → response) + `InvalidModelStateResponseFactory` (menyamakan format error validasi otomatis `[ApiController]`).

## 6. Logging

- **Serilog** structured logging (bukan `Console.WriteLine`) — konfigurasi di `appsettings.json`, mudah dialihkan ke sink lain (Seq/ELK/file) tanpa ubah kode.
- **`CorrelationIdMiddleware`**: membaca `X-Correlation-ID` dari request (atau generate), memasukkannya ke Serilog `LogContext` sehingga **setiap baris log dalam satu request membawa ID yang sama**, mengembalikannya di response header, dan memakainya sebagai `traceId` di semua error response. Kalau caller (frontend/service lain) meneruskan header yang sama, trace bisa disambung antar service.
- Event penting dicatat dengan properti terstruktur: order dibuat, transisi status, stock tidak cukup, replay idempoten, konflik.

Contoh output:

```
[2026-07-10 09:15:01.123 INF] [cid:7f3a9c...] Order 3f2b... created for customer cust-001, total 40000
[2026-07-10 09:15:02.456 WRN] [cid:9e1d2b...] Request rejected with 422 (unprocessable): Insufficient stock for product 1111...
```

## 7. Testing

Test yang menurut saya paling bernilai untuk tugas ini adalah **integration test terhadap PostgreSQL asli** (via `WebApplicationFactory`, connection string dibaca langsung dari `appsettings.json` yang sama dengan aplikasi), karena seluruh strategi concurrency bertumpu pada perilaku locking database — EF in-memory provider atau mock repository sama sekali tidak menguji itu. `ApiFixture` menerapkan script `db/*.sql` di awal run (skip kalau tabel sudah ada), jadi schema test selalu sinkron dengan production.

| Test | Skenario |
|---|---|
| `ScenarioA_ConcurrentStockDeduction_OnlyOneOrderSucceeds` | Stock 15, dua order @10 paralel → tepat satu 201, satu 422, stock akhir 5 |
| `ScenarioB_ConcurrentStatusUpdate_OnlyOneWins` | Shipped vs Cancelled paralel → tepat satu 200, satu 409, stock konsisten dengan pemenang |
| `ScenarioC_IdempotentCreateUnderRace_OnlyOneOrderCreated` | Dua POST key sama paralel → dua response sukses, order id identik, satu order di DB, stock terdeduksi sekali |
| `IdempotencyKeyReuse_WithDifferentPayload_Returns409` | Penyalahgunaan key → 409 |
| `TerminalStatus_CannotBeChanged` | Terminal state immutable + tidak ada double stock restore |
| `CreateOrder_WithNonExistentProduct_Returns422` | Order mereferensikan produk yang tidak ada → 422, bukan 500/korup |

Jalankan: `dotnet test` (butuh koneksi ke database yang dikonfigurasi di `appsettings.json`).

