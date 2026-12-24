# Kế hoạch: FileBlobEmulator thay thế Azurite (Blob + Queue + Table)

Ngày: 2026-12-24. Nhánh: `feat/durable-storage-blob-queue-table`. Trạng thái: **đã duyệt và làm xong**, chờ review và commit. Code hiện tại xem `README.md` và `AGENTS.md`.

## Mục tiêu

- App đang dùng Azurite đổi sang server này mà chỉ cần giữ hoặc đổi connection string.
- Request ghi đã trả thành công thì data không được mất do server tự dọn dẹp hay do process chết giữa chừng.
- Kết nối được bằng: connection string / account key, SAS, Entra ID, Storage Explorer và `az`.

**Không làm:** File share, Data Lake (`.dfs`), nhiều instance chung một kho, versioning.

## Lớp lỗi cần loại bỏ

"Server xóa nội dung dựa trên một danh sách tham chiếu đọc không nhất quán". Azurite mắc lỗi này ở nhiều chỗ
(Azure/Azurite#2921, phân trang GC của nhánh SQL tới 3.37.0, quét không khóa ở 3.38.0). Code hiện tại của repo
có lớp lỗi gần kề: ghi đè bản cũ trước khi bản mới hoàn chỉnh (`CommitBlocksAsync`).

## Thiết kế lưu trữ

Một mô hình chung cho cả block, append, page blob và snapshot:

- **Chunk:** file bất biến, tên GUID. Tên blob không bao giờ thành tên file, nên tên có dấu, khoảng trắng,
  hoa/thường đều dùng được.
- **SQLite** (`WAL`, `synchronous=FULL`): blob, block chờ commit, snapshot, và danh sách `(chunk, offset, length)` theo thứ tự.
  Queue và Table cũng nằm trong SQLite.
- **Thứ tự ghi:** ghi file tạm → fsync → đổi tên → fsync thư mục → transaction SQLite ngắn → mới trả 201.
- **Xóa theo tham chiếu, không quét nền.** Copy và snapshot dùng chung chunk. Trong cùng transaction xóa hoặc ghi đè,
  chunk nào không còn dòng tham chiếu thì bị gỡ, commit xong mới xóa file. Chunk đã gỡ không thể được tham chiếu lại.
- **Đọc trùng lúc xóa:** mở file thất bại thì đọc lại metadata rồi thử lại, không trả nội dung sai.
- **Block chưa commit** hết hạn sau 7 ngày như Azure, xóa theo từng bản ghi cũng bằng cơ chế tham chiếu trên.

Dọn file mồ côi (do process chết giữa chừng) là chỗ nguy hiểm nhất, nên có các chốt chặn:

1. Chỉ chạy lúc khởi động, trước khi nhận request.
2. Khóa độc quyền thư mục data. Bản thứ hai trỏ vào cùng thư mục sẽ không khởi động được.
3. Mã kho ghi ở cả DB lẫn thư mục. Không khớp, hoặc DB trống mà thư mục có chunk: **từ chối khởi động**, không xóa gì.
4. File mồ côi được **chuyển vào `quarantine/`**, không xóa.

## HTTP và xác thực

- Ba cổng 10000 / 10001 / 10002 như Azurite, để `UseDevelopmentStorage=true` và mục emulator của Storage Explorer dùng được.
  Cổng 8080 cũ vẫn phục vụ Blob để không hỏng cấu hình đang chạy.
- Đọc URL thô thay cho route MVC, vì chữ ký tính trên URL đã mã hóa.
- Bỏ giới hạn body mặc định khoảng 30 MB của Kestrel.
- Body luôn được lưu nguyên vẹn, bất kể `Content-Type`. Đo ngày 2026-12-24: code hiện tại lưu blob **0 byte** mà vẫn trả 201 khi
  upload với `application/x-www-form-urlencoded`, trên cả .NET 9 lẫn .NET 10. Nghi do MVC đọc body như form trước controller.
  Test phải so nội dung tải về, không chỉ mã trạng thái, với nhiều `Content-Type` kể cả `multipart/form-data`.
- SharedKey, SharedKeyLite, account SAS, service SAS, user delegation SAS, stored access policy, container public.
  Quy tắc ký lấy theo code Azurite (MIT, ghi nguồn), không viết theo trí nhớ.
- Entra ID: cần HTTPS với chứng chỉ người dùng cung cấp. Kiểm tra issuer, audience, hạn dùng, **không kiểm chữ ký token** (như Azurite).
- **Thay đổi hành vi:** request không xác thực bị từ chối, trừ container public và `/health`.
- Mọi lỗi có `x-ms-error-code`. Blob và Queue trả XML, Table trả JSON.

## Các giai đoạn

| # | Nội dung | Xong khi |
|---|---|---|
| 1 | Lõi lưu trữ, khóa thư mục, phục hồi khi khởi động | Test đồng thời và test `kill -9` không mất blob đã báo thành công |
| 2 | Blob cấp account, container, block blob, SharedKey | SDK .NET và Python upload, đọc, list, xóa được |
| 3 | SAS, Entra ID, container public | Test đúng quyền, sai quyền, hết hạn |
| 4 | Copy, lease, snapshot, tags, batch, append blob, page blob | Kết quả khớp Azurite |
| 5 | Queue | Kết quả khớp Azurite |
| 6 | Table: `$filter`, `$batch`, kiểu dữ liệu, phân trang | Kết quả khớp Azurite. Đây là phần khó đoán nhất |
| 7 | Công cụ nhập từ Azurite | Báo cáo đối chiếu số lượng, độ dài, MD5 |
| 8 | README, Docker, dọn code chết | Image build và chạy được |

## Nhập data từ Azurite

- GC của Azurite chạy ngay khi khởi động, nên quy trình là: dừng Azurite → sao chép **cả DB lẫn thư mục extent** →
  chạy Azurite trên **bản sao** → nhập từ đó.
- Chép blob kèm metadata, content type, tags, snapshot, cùng message Queue và entity Table.
- Blob không đọc được sẽ được liệt kê ra file báo cáo, không dừng cả lượt nhập.
- Giới hạn: thời gian tạo gốc và ETag không giữ được. Nhập Queue chỉ đọc được message đang hiển thị, tối đa 32 message mỗi queue
  do API peek của Azure, muốn lấy hết phải dequeue trên bản sao.

## Kiểm chứng

- Một bộ test chạy bằng SDK thật, chạy trên **cả Azurite lẫn server này** để so hành vi.
- SDK .NET, Python, JS và `az`. Storage Explorer cần kiểm tay.
- `kill -9` chỉ chứng minh trường hợp process chết. Mất điện thật chưa kiểm được.
- **Duyệt kế hoạch này là đồng ý** cho chạy bộ test đầy đủ sau mỗi giai đoạn, dùng thư mục tạm, không đụng data thật.

## Ảnh hưởng tới code hiện có

- Thay `BlobController`, `BlobFileBackend`, `SharedKeyValidator`, `SharedKeyAuthMiddleware`. Xóa `SharedKeyAuthFilter` (không được dùng) và
  Swagger (không mô tả được API Azure).
- `BlobController.cs` đang có một thay đổi chưa commit: xóa một dòng trống. File này sẽ bị thay.
- Nhánh của team không merge, chỉ lấy ý: `/health`, HEALTHCHECK và HEAD (`good-job`), thuộc tính khi list (`feat/dev`),
  bắt buộc xác thực (`codex/fix-sharedkey-auth`), giữ log 14 ngày (`feat-upload`). Các nhánh đó sẽ conflict nếu merge sau này.
- Đã nâng lên **.NET 10 LTS** ngày 2026-12-24, trước khi bắt đầu giai đoạn 1.
- Package mới: `Microsoft.Data.Sqlite`. Riêng cho test: xUnit và Azure SDK.
- Định dạng `blob-data` cũ không đọc được bằng bản mới. Server sẽ từ chối khởi động nếu trỏ vào đó, không xóa gì.
- Khi `BlobFileBackend` cũ bị thay, nâng rule `RS0030` trong `.editorconfig` từ warning lên error.
- Không commit, không push.

## Rủi ro

- Table và các chi tiết điều kiện (ETag, lease) dễ lệch hành vi so với Azure thật. Azurite cũng chỉ gần đúng.
- Ghi chậm hơn Azurite vì có fsync mỗi request. Sẽ đo và báo số.
- SQLite chỉ cho một luồng ghi metadata một lúc. Nội dung file vẫn ghi song song.
