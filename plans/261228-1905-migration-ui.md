# Kế hoạch: màn hình migration trên trang web

Ngày: 2026-12-28. Trạng thái: **đã làm xong** trên nhánh `feat/migration-ui`, chưa commit.

## Mục tiêu

Chuyển dữ liệu từ Azure, Azurite, FileBlobEmulator khác hoặc S3 vào server này bằng trang web, không cần gõ lệnh. Lệnh `migrate` vẫn giữ, cả hai dùng chung một công cụ.

## Màn hình

Bản mẫu bấm được, dữ liệu giả: [261228-migration-ui-prototype.html](designs/261228-migration-ui-prototype.html).

Mục **Migrate** nằm cuối sidebar, cạnh **Connection**.

1. **Nguồn:** chọn một trong ba kiểu.
   - Connection string (Azure, Azurite, FileBlobEmulator).
   - URL có SAS.
   - S3: địa chỉ, region, access key, secret key, tên bucket (để trống là mọi bucket).
2. **Tùy chọn**, mặc định đều tắt: ghi đè dữ liệu khác nhau ở đích, chép message trong queue, chép quyền của Data Lake.
3. **Kiểm tra trước:** chạy thử, không ghi gì. Hiện số container, blob, dung lượng, và những mục sẽ không chép được kèm lý do.
   **Chọn đích:** bảng liệt kê từng container, queue, table của nguồn, tick để chép hoặc bỏ. Với container, bấm vào đích sẽ mở popup duyệt container và thư mục của server này, tạo được container hoặc thư mục mới. Container mới chọn được bucket S3. Nhiều container gộp được vào một container, mỗi cái một thư mục, không được trùng đích.
4. **Chép:** hiện container đang chép, số đã chép trên tổng số của lần kiểm tra, danh sách mục lỗi, nút **Stop**.
5. **Kết quả:** tổng kết, tải được danh sách lỗi. Chạy lại thì chỉ chép phần đã đổi.

Đóng tab hay tải lại trang thì việc chép vẫn tiếp tục, mở lại sẽ thấy tiến độ. Mỗi lúc chỉ chạy một lượt.

## Cách làm

Server chạy công cụ có sẵn thành **một tiến trình con**.

- Công cụ thêm chế độ in tiến độ dạng JSON, từng dòng một. Server đọc các dòng đó, giữ trạng thái trong bộ nhớ và trả qua `GET /api/migration`. Trang web hỏi lại mỗi giây khi đang chạy.
- `POST /api/migration` để bắt đầu, `DELETE /api/migration` để dừng.
- Đích luôn là chính server này, qua các cổng riêng trên `127.0.0.1`. Nhờ vậy không vướng gateway chia theo path, và dữ liệu vẫn đi đúng đường ghi an toàn như mọi client.
- Công cụ được chép vào thư mục `migrator` cạnh chương trình khi build, giống trang web. Chạy từ mã nguồn hay từ image đều có. Image không tăng thêm, vì công cụ đã nằm trong đó.

- Khi tạo container mới, công cụ báo server và đợi trả lời rồi mới chép file đầu tiên, để server kịp gán bucket S3 đã chọn. Gán không được thì container vừa tạo bị xóa và mục đó báo lỗi.
- Đóng stdin nghĩa là dừng, nên server chết thì công cụ cũng tự dừng.

**Đã loại:** đưa code migration vào thẳng server. Server sẽ phải mang thêm toàn bộ Azure SDK, và một lỗi hay việc tốn bộ nhớ khi chép có thể kéo cả server xuống.

## Khóa và an toàn

- Khóa của nguồn chỉ truyền cho tiến trình con qua đầu vào chuẩn (stdin), dòng đầu tiên. Biến môi trường đã loại vì chương trình khác trên máy xem được. Không ghi ra đĩa, log hay tham số dòng lệnh, và API không bao giờ trả lại. Đóng trang thì phải nhập lại.
- Tiến trình con chỉ nhận các biến cần thiết. Mật khẩu database và khóa S3 của server không được truyền sang, để không bị gửi tới địa chỉ người dùng nhập.
- **Rủi ro:** ai có account key sẽ bảo được server kết nối tới địa chỉ bất kỳ, kể cả máy trong mạng nội bộ. Trước giờ server luôn từ chối việc này.
  - Mặc định **bật**, có biến `UI_MIGRATION=off` để tắt hẳn. Nên tắt sau khi chuyển xong nếu trang web mở ra internet.
  - Chặn địa chỉ metadata của cloud (`169.254.0.0/16`, `fe80::/10`), kể cả khi tên miền trỏ tới đó.
- Dùng HTTPS thì tiến trình con chỉ tin đúng chứng chỉ của server này khi nối vào `127.0.0.1`, không tắt kiểm tra chứng chỉ nói chung.

## Giới hạn

- **Server khởi động lại giữa chừng** thì lượt chép dừng. Nhập lại khóa và chạy lại, phần đã chép được bỏ qua.
- **Nhật ký chép** nằm trong `BLOB_ROOT/migrations`. Chạy kiểu S3 và PostgreSQL mà không có volume thì nhật ký mất khi tạo lại container. Lần sau vẫn an toàn nhưng phải so lại từng file, và file đã đổi ở nguồn sẽ bị báo là khác chứ không được chép. Vì vậy cần volume cho tới lần chép cuối.
- **Azurite trên cùng máy:** trong Docker, `localhost` là chính container, nên phải nhập IP của máy. Màn hình nhắc khi gặp địa chỉ này.
- **SDK của Azure** làm mất tên account trong địa chỉ kiểu `http://ten-may:20000/account`. Dùng tên máy thì cổng phải từ 10000 đến 10004, còn lại phải dùng IP. Công cụ từ chối và nói rõ lý do.
- Blob lớn được chép qua file tạm, nên container cần đủ chỗ trống.
- Những gì công cụ không chép được vẫn như cũ: phiên bản cũ, dữ liệu đã xóa mềm, lease, ETag và ngày tạo.

## Các bước

Công cụ hiện chỉ đổi được tên khi chép đúng một container. Phải thêm bảng "nguồn sang đích" cho mọi loại, kèm thư mục đích cho blob (cả snapshot và quyền Data Lake), và nhật ký chép phải ghi cả đích để đổi đích không bị nhầm là đã chép.

| Bước | File chính |
|---|---|
| 1. In tiến độ dạng JSON, không đổi kết quả của lệnh hiện có | `StorageMigrator/MigrationReport.cs`, `MigrationOptions.cs`, `Program.cs` |
| 2. Chạy, theo dõi, dừng tiến trình con, dừng theo khi server tắt | `FileBlobEmulator/Ui/MigrationRunner.cs` (mới), `UiEndpoint.cs` |
| 3. Biến `UI_MIGRATION`, thư mục `migrations`, chép công cụ khi build | `ServerOptions.cs`, `DataDirectory.cs`, `FileBlobEmulator.csproj`, `Dockerfile` |
| 4. Màn hình | `storage-ui/src/api/migration.ts`, `screens/migrate.tsx` (mới), `screens/shell.tsx` |
| 5. Tài liệu | `README.md`, `DOCKER_HUB_README.md`, `AGENTS.md` |

## Kiểm tra

- Chép từ một FileBlobEmulator khác và từ S3 thử qua API: đủ dữ liệu, header, metadata, tag.
- Khóa của nguồn không xuất hiện trong log, câu trả lời của API, file trên đĩa và danh sách tiến trình.
- Khóa S3 và mật khẩu database của server không có trong môi trường của tiến trình con.
- Bấm Stop, tắt server giữa chừng, chạy lại: không mất, không trùng dữ liệu, không còn tiến trình con sót lại.
- Chưa đăng nhập, gọi từ trang khác, `UI_MIGRATION=off`, địa chỉ metadata: đều bị từ chối.
- HTTPS, gateway theo tên miền và theo path.
- Trình duyệt: kiểm tra trước, chép, tải lại trang giữa chừng, dừng, sai khóa, màn hình hẹp.
- Image: chép thử bằng API ngay trong container.

Chưa kiểm được: Azure và AWS thật.

## Thứ tự với phần đang có

Phần thư mục, đổi tên, di chuyển và lệnh `migrate` đã xong nhưng chưa commit. Nên commit và mở PR phần đó trước, rồi làm màn hình này ở nhánh `feat/migration-ui`, để mỗi PR dễ xem. Cả hai cùng vào bản v1.2.0.
