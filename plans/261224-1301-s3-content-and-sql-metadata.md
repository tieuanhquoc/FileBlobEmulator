# Kế hoạch: nội dung trên S3, metadata trên nhiều loại SQL

Ngày: 2026-12-24. Nhánh nền: `feat/durable-storage-blob-queue-table` (commit `56535fe`). Trạng thái: **đã duyệt và làm xong ngày 24/12/2026, chưa commit**. Kết quả ở mục cuối. README là tài liệu mô tả code hiện tại.

## Mục tiêu

- Nội dung blob lưu được ở S3 hoặc dịch vụ tương thích S3, thay cho ổ cứng.
- Metadata, queue và table lưu được ở PostgreSQL, SQL Server hoặc MySQL, thay cho file SQLite.
- Hai lựa chọn độc lập. App dùng Azure SDK không phải đổi gì.
- Giữ nguyên cam kết: đã trả 201 thì data không mất do server tự dọn hay do process chết giữa chừng.

| | SQLite | PostgreSQL / SQL Server / MySQL |
|---|---|---|
| **Ổ cứng** | Mặc định, như hiện nay | Được |
| **S3** | Được, nhưng mất file SQLite là mất hết tên và cấu trúc blob | Được, không cần ổ đĩa bền cho container |

Đề xuất giữ ổ cứng và SQLite làm mặc định, để chạy local không phải cài gì và kho đang có vẫn mở được.

**Không làm:** nhiều server cùng ghi một kho, File share, Data Lake, versioning, MariaDB và Oracle, tự gộp các object nhỏ.

## Hiện trạng đã đọc trong code

- `Storage/ChunkStore.cs` gắn với file: ghi `incoming/`, fsync, đổi tên, xóa sau commit. `BlobContentStream` mở `FileStream`.
- `Storage/MetadataDatabase.cs` gắn với SQLite: một thread ghi, gộp tối đa 64 thay đổi mỗi transaction.
- Repository nhận `SqliteDataReader` và viết SQL riêng của SQLite: `?1`, `ON CONFLICT`, `LIMIT`, `last_insert_rowid()`, so sánh cặp `(a, b) > (x, y)`, `COLLATE NOCASE`.
- 27 chỗ gọi `Database.Read` đồng bộ, 31 chỗ gọi `WriteAsync`.
- Khóa chống hai server là file `.lock` trong thư mục data. Khóa này không bảo vệ được S3 và SQL từ xa.

## Lớp lỗi phải tránh

1. **Xóa nội dung theo danh sách tham chiếu không nhất quán.** Đây là lỗi GC của Azurite. Vẫn không có job quét và xóa. Object chỉ bị xóa sau khi transaction gỡ tham chiếu cuối đã commit chắc chắn.
2. **Không biết commit thành công hay chưa.** Với SQLite gần như chỉ gặp khi đĩa lỗi. Với SQL qua mạng, kết nối có thể đứt đúng lúc commit.
3. **Hai server cùng ghi một kho.** Mỗi server giữ danh sách file đang đọc trong bộ nhớ riêng, nên server này có thể xóa object mà server kia đang dùng.
4. **Mỗi SQL so sánh chuỗi một kiểu.** Phân biệt hoa thường, dấu, khoảng trắng cuối và thứ tự sắp xếp đều khác nhau, có thể làm hai blob khác tên bị coi là một.

## Thiết kế

### 1. Nơi lưu nội dung

- Tách interface `IContentStore` với hai bản: `DiskContentStore` (code hiện tại) và `S3ContentStore`. Phần giữ file đang đọc (pin) và xóa sau commit nằm ở lớp chung, không viết hai lần.
- Thứ tự ghi trên S3: tải object lên, S3 xác nhận, commit SQL, rồi mới trả 201. Tên object là GUID và không bao giờ bị ghi đè.
- Body được gom theo từng phần 8 MB trong bộ nhớ. Nhỏ hơn một phần thì gửi một lần, lớn hơn thì dùng multipart. Không ghi tạm xuống ổ cứng. Giới hạn tổng bộ nhớ đệm của các request chạy cùng lúc.
- Đọc bằng Range. Đứt giữa chừng thì đọc tiếp từ vị trí đang dở.
- SDK AWS đặt `WHEN_REQUIRED` cho checksum khi dùng endpoint riêng, vì vài dịch vụ tương thích S3 từ chối header checksum mới. Vẫn gửi `Content-MD5` cho mỗi lần tải lên.

**Xóa object sau commit:** transaction gỡ tham chiếu cuối cũng ghi mã object vào bảng `pending_deletes`. Xóa object xong mới xóa dòng đó, lỗi thì thử lại, kể cả sau khi khởi động lại. Đây không phải GC: server chỉ xóa đúng những mã đã được gỡ trong transaction, không bao giờ suy đoán cái gì không còn dùng.

**Object thừa do upload xong mà chưa commit thì process chết:** không liệt kê bucket lúc khởi động, vì mỗi lần chỉ lấy được 1000 object. Thêm lệnh `verify` chạy tay, chỉ **báo cáo** object thừa và object thiếu, không xóa. Multipart dở dang thì hướng dẫn đặt lifecycle rule `AbortIncompleteMultipartUpload`.

### 2. Nơi lưu metadata

- Tiếp tục viết SQL trực tiếp, không dùng EF Core. Logic ghi gộp, savepoint và gỡ tham chiếu đang dựa vào SQL rõ ràng, và lượng SQL ít.
- Repository dùng kiểu chung `DbDataReader`. Mỗi loại SQL có một `SqlDialect` lo phần khác nhau: tham số, upsert, giới hạn số dòng, lấy id mới, so sánh cặp khóa, schema, khóa và kiểm cấu hình.
- Tên blob, khóa entity và các chuỗi cần so sánh lưu dạng **byte UTF-8** trên ba loại SQL mới. Kết quả so sánh giống nhau ở mọi loại và đúng thứ tự Azure, không phụ thuộc collation của server. SQLite giữ schema cũ vì đã so sánh theo byte.
- Tên table không phân biệt hoa thường: lưu thêm một cột tên đã đổi về chữ thường.

**Khóa dài.** Tên blob tối đa 1.024 ký tự, tức có thể tới 3.072 byte, chưa kể id container và snapshot. Giới hạn khóa index là 1.700 byte ở SQL Server (900 nếu clustered), 3.072 byte ở MySQL InnoDB, khoảng một phần ba trang (trang mặc định 8 KB) ở PostgreSQL. Vì vậy:
- Tính duy nhất dựa trên cột băm SHA-256 của tên, và vẫn so lại tên đầy đủ khi đọc.
- Liệt kê theo trang dựa trên index của phần đầu tên. Server đọc theo thứ tự phần đầu, luôn đọc trọn nhóm cuối có cùng phần đầu, rồi xếp nhóm đó theo tên đầy đủ trong bộ nhớ bằng `Utf8Order`. Không để SQL sắp xếp theo tên đầy đủ, vì có loại sẽ đọc và xếp lại toàn bộ phần còn lại ở mỗi trang.
- Test phải chứng minh số dòng đọc mỗi trang có giới hạn, không chỉ là "có dùng index". Nhiều tên rất dài có cùng phần đầu là trường hợp chậm nhất.
- Áp dụng cùng cách cho entity (nhóm theo cặp PartitionKey và RowKey) và tên blob trong bảng block.

**Commit không rõ kết quả.** Mỗi transaction ghi kèm một mã lô vào cùng dòng `epoch`.
- Lỗi **trước** khi gửi lệnh commit: chắc chắn chưa vào, xóa object mới tải lên được.
- Lỗi **trong lúc** commit: server nối lại, **khóa dòng `epoch` trước** rồi mới đọc mã lô. Phải khóa trước, vì kết nối cũ có thể vẫn đang commit. Đọc sớm sẽ tưởng là chưa vào và xóa nhầm object.
- Không lấy được khóa thì coi là chưa rõ: giữ object và trả lỗi.

**Một server cho một kho.** Lúc khởi động, server lấy khóa trong SQL và tăng số `epoch`. Mỗi transaction ghi đều khóa và kiểm dòng `epoch`. Server cũ mất kết nối rồi quay lại sẽ thấy số đã đổi, bị từ chối ghi và tự dừng.

**Ghép nhầm cặp.** Mã kho nằm cả trong SQL lẫn object `store.id` ở S3. Hai mã khác nhau, thiếu một bên, hoặc bucket prefix đã có thứ lạ thì từ chối khởi động và không đổi gì, như bản hiện tại.

**Cấu hình SQL có thể làm mất data.** Lúc khởi động kiểm và từ chối chạy khi thấy: `fsync` tắt ở PostgreSQL, `innodb_flush_log_at_trx_commit` khác 1 ở MySQL, `DELAYED_DURABILITY = FORCED` ở SQL Server. PostgreSQL đặt `synchronous_commit = on` cho từng kết nối. MySQL có bật binlog thì cần thêm `sync_binlog = 1`.

**Kiểu cột.** MySQL dùng `LONGTEXT` (loại `TEXT` chỉ chứa 64 KB) và bật chế độ strict cho từng kết nối, để không bị cắt chuỗi âm thầm. JSON lưu dạng text thường.

**Đồng hồ.** Lưu mốc thời gian lớn nhất đã dùng vào dòng `epoch` và đọc lại lúc khởi động, để ETag không lặp khi container chuyển sang máy có giờ chậm hơn.

**Đọc.** Mỗi lần đọc phải thấy một ảnh nhất quán: `REPEATABLE READ` ở PostgreSQL và MySQL, `SNAPSHOT` ở SQL Server. SQL Server cần bật `ALLOW_SNAPSHOT_ISOLATION` một lần cho database, server báo lệnh cần chạy nếu chưa bật. `Read` đổi thành `ReadAsync`, chạy trên nhóm thread có giới hạn để SQL chậm không làm nghẽn các request khác.

### 3. Cấu hình

| Biến | Ý nghĩa |
|---|---|
| `CONTENT_STORE` | `disk` (mặc định) hoặc `s3` |
| `S3_BUCKET`, `S3_PREFIX`, `S3_REGION` | Nơi lưu. Bucket phải có sẵn, server không tự tạo |
| `S3_ENDPOINT`, `S3_PATH_STYLE` | Cho dịch vụ tương thích S3 |
| `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` | Theo cách chuẩn của AWS SDK, dùng được cả IAM role |
| `METADATA_STORE` | `sqlite` (mặc định), `postgres`, `sqlserver`, `mysql` |
| `METADATA_CONNECTION` | Connection string. Không bao giờ in ra log |

Package thêm, đều hỗ trợ .NET 10: `AWSSDK.S3` (Apache-2.0), `Npgsql` (PostgreSQL), `Microsoft.Data.SqlClient` (MIT), `MySqlConnector` (MIT).

### 4. Chuyển data

Dùng lại `src/tools/AzuriteImporter`, vì nó chép qua Azure API nên nguồn có thể là chính FileBlobEmulator. Chạy server cũ và server mới song song, chép, rồi đổi connection string. Công cụ đọc lại từng blob để so. Giới hạn hiện có vẫn còn: không chép lease, block chưa commit, cấu hình service, và ETag sẽ mới.

## Các bước

| Bước | Việc | Xong khi |
|---|---|---|
| 1 | Tách interface nội dung và dialect SQL, chưa thêm backend mới | 99 test cũ đạt, kho cũ mở được |
| 2 | PostgreSQL, gồm khóa dài, epoch và mã lô. Đo tốc độ với độ trễ mạng thêm 1 ms | Test đạt trên PostgreSQL, có số đo để quyết định trước khi làm tiếp |
| 3 | SQL Server, rồi MySQL | Test đạt trên từng loại |
| 4 | S3 và lệnh `verify` | Test đạt trên S3 giả lập |
| 5 | Test phá hoại trên mọi backend và đo tốc độ S3 | Bảng dưới đạt |
| 6 | README, Docker Hub README, AGENTS.md, compose mẫu | Chạy đúng theo tài liệu |

Có thể dừng sau bước bất kỳ mà bản đang có vẫn dùng được.

## Kiểm chứng

Bộ test hiện tại chạy lại cho 4 loại SQL với ổ cứng, và S3 với SQLite, S3 với PostgreSQL. Không chạy đủ 8 tổ hợp, vì hai phần độc lập nhau.

`DurabilityTests` và `UncommittedBlockTests` mở thẳng `metadata.db` và thư mục `chunks/`, nên chỉ chạy được với backend cũ. Mỗi backend mới cần bản tương đương: đọc bằng kết nối SQL khác và liệt kê bucket test.

| Tình huống | Kết quả phải có |
|---|---|
| Giết server giữa lúc ghi | Mọi ghi đã báo thành công đọc lại đúng |
| Ngắt mạng SQL ngay lúc commit | Không mất, không báo sai kết quả, không xóa nhầm object |
| Commit bị treo rồi mới vào sau khi server đã nối lại | Object không bị xóa nhầm |
| Chết giữa commit và lúc xóa object | Khởi động lại thì xóa nốt đúng object đó |
| S3 lỗi hoặc đứt giữa lúc tải lên | Trả lỗi, blob cũ còn nguyên |
| Hai server cùng một kho | Server thứ hai không chạy, server cũ mất khóa không ghi được nữa |
| Tên khác nhau ở hoa thường, dấu, khoảng trắng cuối, emoji, dài 1.024 ký tự | Là các blob riêng, liệt kê đúng thứ tự |
| Đọc file 100 MB trong lúc bị ghi đè | Đọc đủ nội dung cũ |

SQL và S3 giả lập chạy trong Docker và được dọn sau khi test. Repo cộng đồng của MinIO đã bị lưu trữ (archived) trong năm 2026, nên đề xuất test bằng SeaweedFS. AWS S3 hoặc Cloudflare R2 thật cần tài khoản của anh, em không tự tạo.

## Rủi ro

- **Chậm hơn với thao tác nhỏ.** Mỗi lần ghi thêm một lượt đi về S3 và nhiều lượt tới SQL. Chỉ một luồng ghi SQL, nên queue và table chịu ảnh hưởng rõ nhất. Chưa đo, sẽ đo ngay ở bước 2.
- **Blob nhiều mảnh nhỏ.** Append blob hoặc block nhỏ tạo mỗi mảnh một object, đọc lại tốn nhiều request.
- **Lifecycle xóa object** đặt nhầm trên bucket sẽ làm mất data. README phải cảnh báo, chỉ dùng rule cho multipart dở dang.
- **Nhân bản database.** Bản sao SQL hoặc `metadata.db` có cùng mã kho. Chạy nó với cùng bucket và prefix thì nó có thể xóa object của bản gốc, và server không tự phát hiện được. README phải cảnh báo: bản sao cần prefix riêng.
- **Khôi phục SQL từ bản sao lưu cũ** có thể trỏ tới object đã xóa. Nên bật versioning của bucket và giữ bản cũ lâu hơn thời hạn sao lưu SQL.
- **Hồi quy** do sửa lớp lưu trữ đang chạy tốt. Bước 1 tách riêng để thấy lỗi trước khi thêm backend.

## Nguồn

- [Giới hạn của SQL Server](https://learn.microsoft.com/en-us/sql/sql-server/maximum-capacity-specifications-for-sql-server), [InnoDB](https://dev.mysql.com/doc/refman/8.4/en/innodb-limits.html), [btree của PostgreSQL](https://www.postgresql.org/docs/current/btree.html)
- [Tên blob của Azure](https://learn.microsoft.com/en-us/rest/api/storageservices/naming-and-referencing-containers--blobs--and-metadata)
- [Tính nhất quán của S3](https://docs.aws.amazon.com/AmazonS3/latest/userguide/Welcome.html), [checksum của AWS SDK](https://docs.aws.amazon.com/sdkref/latest/guide/feature-dataintegrity.html)
- [Repo MinIO](https://github.com/minio/minio), [bài về việc MinIO bị archive](https://itsfoss.com/news/minio-moves-away-from-open-source/)

## Mặc định đề xuất, anh đổi được

1. Thứ tự: PostgreSQL, SQL Server, MySQL.
2. Test S3 bằng SeaweedFS. Nếu sẽ chạy thật trên AWS hoặc R2 thì cần thêm một lượt thử trên đó.

## Kết quả, ngày 24/12/2026

### Test

146 test, chạy với code cuối cùng trên macOS. Database và S3 giả lập (SeaweedFS 3.88) nằm trong Docker cùng máy. Test bị bỏ qua là test của backend khác.

| Nội dung | Metadata | Đạt | Bỏ qua | Lỗi |
|---|---|---|---|---|
| Ổ cứng | SQLite | 116 | 30 | 0 |
| Ổ cứng | PostgreSQL 17 | 128 | 18 | 0 |
| Ổ cứng | SQL Server 2022 | 128 | 18 | 0 |
| Ổ cứng | MySQL 8.4 | 128 | 18 | 0 |
| S3 | SQLite | 130 | 16 | 0 |
| S3 | PostgreSQL 17 | 143 | 3 | 0 |

Image build từ `Dockerfile` ở gốc repo cũng đã chạy thử: `compose.sample.yml` với S3 giả lập, rồi MySQL và SQL Server với ổ cứng. Mỗi lần gồm ghi, đọc, `verify`, khởi động lại rồi đọc lại. Riêng bản compose thì xóa hẳn container và tạo lại, data vẫn đủ.

### Tốc độ

Đo một lần cho mỗi ô, bản Release, S3 và PostgreSQL trong Docker cùng máy nên gần như không có độ trễ mạng. Đo trước các sửa đổi cuối về xử lý lỗi. Chưa đo SQL Server và MySQL.

| | Ổ cứng + SQLite | S3 + SQLite | S3 + PostgreSQL |
|---|---|---|---|
| Ghi 4 KB, 1 luồng (lần/giây) | 134 | 95 | 55 |
| Ghi 4 KB, 16 luồng (lần/giây) | 314 | 614 | 160 |
| Đọc 4 KB, 16 luồng (lần/giây) | 924 | 614 | 468 |
| Ghi 1 MB, 8 luồng (MB/giây) | 212 | 97 | 71 |
| Ghi 100 MB (MB/giây) | 293 | 94 | 69 |
| Đọc 100 MB (MB/giây) | 594 | 316 | 193 |
| Gửi queue, 16 luồng (lần/giây) | 816 | 506 | 621 |
| Ghi table, 16 luồng (lần/giây) | 882 | 670 | 594 |

PostgreSQL với ổ cứng, khi thêm 1 ms độ trễ mạng: ghi 4 KB một luồng giảm từ 126 còn 44 lần/giây, 16 luồng từ 375 còn 108, queue từ 1016 còn 335, table từ 912 còn 200.

### Lỗi tìm thấy khi test phá hoại, đã sửa

- **Server sập khi kết nối đứt đúng lúc commit.** Driver PostgreSQL đôi khi ném loại lỗi không có trong tài liệu, và lỗi đó thoát khỏi luồng ghi. Giờ code chỉ gọi driver hoặc SDK thì bắt mọi lỗi, không liệt kê loại. Test: `DriverFaultTests`.
- **Trả 500 khi S3 báo 404 mà object không thiếu**, ví dụ `NoSuchUpload` lúc gửi lại lệnh kết thúc upload. Giờ chỉ mã `NoSuchKey` mới là thiếu object.
- **Chờ vô hạn khi S3 nhận kết nối mà không trả lời.** Giờ mọi lời gọi S3 có thời hạn.
- **Tắt server rất lâu khi S3 không trả lời.** Việc xóa object được giới hạn 10 giây lúc tắt, phần còn lại làm ở lần chạy sau.
- **Cả hai Dockerfile thiếu thư viện Kerberos** mà driver PostgreSQL tìm, nên server in lỗi dù vẫn chạy.

### Khác với kế hoạch

- Sau khi process bị giết giữa lúc upload, S3 có thể còn object không ai dùng. Test cho phép điều đó, `verify` báo cáo, không có gì tự xóa.
- Sau lần tắt đột ngột, server mới chờ khoảng 7 giây để chắc server cũ đã dừng.
- `Microsoft.Bcl.Cryptography` được ghim phiên bản, vì bản mà `Microsoft.Data.SqlClient` kéo theo có lỗ hổng.

### Chưa kiểm

- AWS S3 và Cloudflare R2 thật, cần tài khoản.
- Storage Explorer.
- MariaDB thật. Việc từ chối được thử bằng MySQL với phiên bản giả trong lời chào.
- Database ở máy khác với độ trễ thật, và server chạy nhiều ngày.
