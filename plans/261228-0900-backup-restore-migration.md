# Kế hoạch: backup, restore và migration

Ngày: 2026-12-28. Trạng thái: **đã làm** trên nhánh `feat/backup-restore-migration`, chưa commit. Còn thiếu: thử với Azure thật.

## Mục tiêu

1. **Backup và restore** một kho của server này, giữ nguyên mọi thứ, chuyển được giữa các loại database và giữa ổ cứng với S3.
2. **Migration** từ kho đang có ở nơi khác: Azure Storage, Azurite, S3 (AWS, MinIO và các bản tương thích).

Hai việc cần hai công cụ, vì nguồn khác nhau:

| | Backup, restore | Migration |
|---|---|---|
| Nguồn | Kho của chính server này | Server khác, qua API công khai |
| Đọc bằng | Database và nội dung, trực tiếp | Azure SDK, S3 SDK |
| Giữ được | Tất cả, kể cả ETag, thời gian, snapshot, phiên bản cũ, dữ liệu đã xóa mềm | Những gì API cho đọc và ghi. ETag và thời gian là mới |
| Nằm ở | Lệnh của server, cạnh `verify`, nên có sẵn trong Docker image | Công cụ riêng, mở rộng từ `AzuriteImporter` |

## Hiện có gì

Đã đọc trong code ngày 28/12/2026:

- `AzuriteImporter` chép container, blob, snapshot, queue, table qua Azure SDK và đọc lại từng blob để so. **Không chép** file share, quyền của Data Lake, cấu hình service.
- Chạy lại công cụ này phải tải lại toàn bộ dữ liệu ở cả hai phía để so. Với Azure thật thì chậm và tốn phí tải ra.
- Mỗi blob được chép ra file tạm trước, cùng với mọi snapshot của nó, 8 blob một lúc. Blob rất lớn có thể làm đầy đĩa.
- Message trong queue được đọc bằng cách nhận về, nên bị ẩn tới 10 phút và tăng số lần nhận. Với Azurite thì được, với queue đang chạy thật thì có thể đẩy message sang hàng lỗi của app.
- Backup hiện làm tay, phải dừng server.

## Phần A: `backup` và `restore`

```bash
docker exec storage dotnet FileBlobEmulator.dll backup /backup
dotnet FileBlobEmulator.dll check-backup /backup
dotnet FileBlobEmulator.dll restore /backup
```

### Vì sao backup được khi server đang chạy

Nội dung nằm trong các mảnh (chunk) không bao giờ bị sửa, chỉ bị xóa sau khi database đã bỏ tham chiếu cuối. Vì vậy:

1. Đọc toàn bộ database trong một giao dịch đọc, được ảnh chụp ở **một thời điểm**.
2. Chép các mảnh mà ảnh chụp cần và bản backup chưa có.
3. Nếu có mảnh đã bị xóa trong lúc chép, đọc lại database và chép phần còn thiếu. Lặp tới khi đủ.
4. Ghi file kê khai sau cùng. Không có file kê khai thì không phải là bản backup.

Server ghi đè liên tục có thể khiến bước 3 lặp mãi. Sau một số lần cố định, lệnh dừng với lỗi và đề nghị tạm ngừng ghi. Không bao giờ ghi ra một bản thiếu.

Mảnh không có trong kho nhưng database vẫn cần thì là **mất dữ liệu thật**, khác với bị xóa trong lúc chép. Lệnh báo tên blob giống `verify` và kết thúc với mã lỗi.

### Thư mục backup

```
/backup
├── chunks/ab/<id>              nội dung, dùng chung cho mọi lần backup
└── snapshots/<thời điểm>/
    ├── containers.jsonl ...    mỗi bảng một file
    └── manifest.json           phiên bản, số dòng, SHA-256 của từng file và từng mảnh
```

- **Lần sau chỉ chép phần mới**, vì mảnh đã có thì không đổi.
- Giá trị ghi ở dạng trung lập, tên lưu nguyên văn thay cho khóa đã mã hóa. Nhờ đó backup từ SQLite restore được sang PostgreSQL, và ngược lại.
- Có lưu block chưa commit. Không lưu khóa ghi (`writer`) và danh sách chờ xóa (`pending_deletes`), chỉ giữ mốc thời gian cuối để ETag mới không trùng ETag cũ.
- **Không có lệnh dọn backup cũ.** Muốn bỏ thì bắt đầu thư mục mới rồi xóa thư mục cũ. Tự tìm mảnh không dùng để xóa chính là cách Azurite làm mất dữ liệu.
- Backup chứa toàn bộ dữ liệu và không được mã hóa. Tài liệu sẽ nói rõ. Account key không nằm trong đó.

### Restore

- Chỉ nạp vào **kho trống**. Có dữ liệu thì từ chối, không có tùy chọn ghi đè.
- Thứ tự giống lúc server ghi: nội dung trước, database sau.
- So SHA-256 của từng mảnh khi đọc, sau cùng so số dòng và chạy `verify`.
- Kho đang restore dở được đánh dấu, server từ chối mở nó. Restore xong mới bỏ dấu.
- Kho mới có mã kho riêng, nên bản gốc và bản restore không thể nhầm nội dung của nhau.
- Bản backup từ phiên bản mới hơn thì bị từ chối. Bản cũ hơn được nâng cấp khi đọc.

### Để không quên bảng khi thêm tính năng

Danh sách bảng và cột cần backup khai báo ở một chỗ. Một test so danh sách đó với bảng thật trong database, thiếu bảng hay cột nào thì đỏ.

## Phần B: công cụ `StorageMigrator`

Đổi tên từ `AzuriteImporter`, vì nguồn không còn là riêng Azurite. Đích là connection string của server này.

### Nguồn

| Nguồn | Chép | Không chép |
|---|---|---|
| Azure, Azurite, server này | Blob, snapshot, tag, quyền container, table, file share, thư mục và quyền Data Lake | Phiên bản cũ, dữ liệu đã xóa mềm, lease, blob ở tầng Archive |
| S3 | File, content type và các header, metadata, tag | Phiên bản cũ, quyền truy cập, luật vòng đời, file ở Glacier |

Thứ gì không chép được thì in tên và lý do, mã thoát là 2.

- **Queue phải bật riêng** bằng `--queue-messages`, vì đọc message làm thay đổi nguồn. Mặc định chỉ tạo queue.
- **Chỉ đọc nguồn**, trừ tùy chọn trên.

### S3 sang Blob

| S3 | Đích | Khi không khớp |
|---|---|---|
| Bucket | Container cùng tên, đổi được bằng `--container` | Tên có dấu chấm không hợp lệ, yêu cầu chỉ định tên |
| Key | Tên blob, giữ nguyên | Tên mà SDK có thể đổi, như có `//`, `..` hoặc kết thúc bằng `/`, được kiểm riêng và báo nếu không giữ được |
| Metadata `my-key` | `my_key` | Azure không cho dấu gạch ngang. Hai tên thành trùng nhau thì báo, không tự chọn |
| Tag | Tag | Ký tự không được phép thì báo |

- Khóa S3 lấy từ AWS profile hoặc biến môi trường, không nhận qua tham số.
- Bucket có `store.id` là kho nội bộ của server này. Công cụ từ chối và chỉ sang `backup`, vì chép các mảnh ra thì mất hết tên.

### Kho lớn và chuyển dần

- **Nhật ký** ghi ETag của nguồn và đích sau mỗi blob đã chép và đã so. Chạy lại thì bỏ qua blob mà cả hai ETag không đổi, không tải lại.
- Nhờ vậy chuyển gần như không gián đoạn: chạy lần đầu khi app vẫn dùng kho cũ, ngừng ghi, chạy lần hai cho phần thay đổi, rồi đổi connection string.
- Blob đã bị xóa ở nguồn giữa hai lần chạy thì **chỉ báo**, không tự xóa ở đích.
- Blob lớn được chép theo luồng, không giữ trọn trong file tạm.
- `--dry-run` đếm số file, dung lượng và liệt kê tên sẽ có vấn đề, trước khi chép.
- `--include <container hoặc bucket>` để chuyển từng phần.

## Các bước

Mỗi bước có test và chạy được riêng.

| Bước | Việc | Xong khi |
|---|---|---|
| 1 | `backup`, `check-backup` | Backup trong lúc 8 client ghi và xóa, bản nào cũng qua kiểm tra |
| 2 | `restore` | Bốn loại database restore chéo nhau, đọc lại giống hệt, kể cả ETag |
| 3 | Đổi tên công cụ, nhật ký, chép theo luồng, `--dry-run` | Ngắt giữa chừng rồi chạy lại không chép lại phần đã xong |
| 4 | Thêm file share và Data Lake | Chép giữa hai server, so từng file, thư mục và quyền |
| 5 | Nguồn S3 | Chép từ S3 trên homelab, gồm các tên khó ở bảng trên |
| 6 | README, trang Docker Hub, `AGENTS.md` | Có hướng dẫn chuyển từng loại nguồn và khôi phục sau sự cố |

Test bắt buộc cho phần A:

- Tắt đột ngột giữa lúc backup, rồi giữa lúc restore. Không bản nào bị nhận nhầm là hoàn chỉnh.
- Sửa một byte trong mảnh và trong file bảng của backup, `check-backup` và `restore` đều phát hiện.
- Đĩa đích đầy khi đang backup.
- Tên dài hơn giới hạn chỉ mục, tên có dấu, emoji và ký tự 0.

## Rủi ro

| Rủi ro | Cách xử lý |
|---|---|
| Backup dài giữ giao dịch đọc lâu, SQLite không thu gọn được file WAL | Đọc bảng ra đĩa xong là đóng giao dịch, rồi mới chép nội dung |
| Database lớn không vừa bộ nhớ | Đọc và ghi từng dòng. `Db.Query` hiện nạp hết vào bộ nhớ nên cần thêm cách đọc theo luồng |
| Backup nằm cùng ổ đĩa với kho | Tài liệu khuyên dùng ổ hoặc máy khác. Không có cảnh báo tự động, vì trong Docker không nhận ra chắc chắn được cùng ổ hay không |
| Azure thật khác Azurite | Em không có tài khoản Azure. Cần anh cho thử trên một container nhỏ, nếu không thì tài liệu ghi là chưa kiểm |
| Phí tải ra từ Azure hoặc AWS | `--dry-run` in tổng dung lượng trước |

## Không làm

- Đồng bộ hai chiều hoặc liên tục.
- Chuyển từ server này ra S3 hoặc Azure.
- Đặt lịch backup trong server. Cron hoặc Docker gọi lệnh là đủ.
- Ghi backup thẳng lên S3. Backup ra thư mục rồi dùng công cụ sẵn có để đẩy đi.

## Cần anh quyết

1. **Phạm vi:** làm cả hai phần, hay phần nào trước? Đề xuất làm phần A trước, vì nó cũng thay cho bước sao lưu tay khi nâng cấp container `storage`.
2. **Nguồn đầu tiên cần chuyển** là Azure hay S3, khoảng bao nhiêu GB và bao nhiêu file? Nếu là S3 thì bước 5 làm trước bước 4.
3. **Queue:** mặc định không chép message, đồng ý không?
4. **S3 trên homelab:** địa chỉ và tên AWS profile, cần cho bước 5 và cho phần test S3 còn thiếu của PR 7.
