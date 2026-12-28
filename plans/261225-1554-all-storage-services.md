# Kế hoạch: hỗ trợ đủ các service của Azure Storage

Ngày: 2026-12-25. Trạng thái: **đã làm xong ngày 2026-12-26**, chưa commit. Code và README là chuẩn, tài liệu này giữ lại lý do.

## Hiện có gì, thiếu gì

Nguồn: bản mô tả API chính thức trong repo `Azure/azure-rest-api-specs`, tải ngày 25/12/2026. Với Blob và Queue, từng thao tác được gửi vào container đang chạy để xem server có nhận ra không. "Nhận ra" chưa có nghĩa là mọi tùy chọn đều đúng. Table được so bằng cách đọc code.

| Service | Phiên bản API | Thao tác | Server nhận ra |
|---|---|---|---|
| Blob | 2027-03-07 | 73 | 62 |
| Queue | 2026-04-06 | 17 | 16 |
| Table | 2019-02-02 | 14 | 14 |
| File | 2027-03-07 | 54 | 0 |
| Data Lake Gen2 | 2026-06-06 | 19 | 0 |

Azure Storage chỉ có năm service này qua API. SMB, NFS và SFTP là giao thức mạng khác, không phải service riêng.

**11 thao tác Blob thiếu:** Container_Restore, Container_Rename, Container_CreateSession, Blob_GetLayout, Blob_Undelete, Blob_SetExpiry, Blob_SetImmutabilityPolicy, Blob_DeleteImmutabilityPolicy, Blob_SetLegalHold, PageBlob_CopyIncremental, Blob_Query. **Queue thiếu:** Service_GetUserDelegationKey.

## Lỗi đang có, sửa trước tiên

Server **bỏ qua** một số tùy chọn làm đổi nghĩa request thay vì từ chối. Đã thử bằng SDK JavaScript ngày 25/12/2026:

| Yêu cầu | Server làm |
|---|---|
| Upload kèm legal hold | Báo thành công, sau đó vẫn cho xóa |
| Upload kèm hạn giữ (immutability) | Báo thành công, sau đó vẫn cho ghi đè |
| Đổi tag với điều kiện ETag sai | Vẫn đổi |
| Tạo container với encryption scope | Báo thành công, không mã hóa |

Lớp lỗi: danh sách chặn chỉ có vài header, nên header mới của Azure tự động bị bỏ qua. Sửa chung: đảo thành danh sách header **được hiểu** cho mỗi service, mọi header `x-ms-` khác bị từ chối, trừ nhóm chỉ để theo dõi như `x-ms-client-request-id`. Test chạy trên mọi header trong mô tả API. **Rủi ro:** app gửi header lạ nhưng vô hại sẽ bắt đầu bị từ chối, nên phải chạy lại đủ các SDK.

## Phạm vi đề nghị

| Phần | Nội dung |
|---|---|
| A. Sửa lỗi trên | Từ chối thứ chưa hỗ trợ, rồi hỗ trợ dần ở phần D |
| B. Azure Files | Chi tiết ở dưới |
| C. Data Lake Gen2 | Phục vụ ngay trên cổng Blob, xem *Đã đo* ở dưới. Cùng data với Blob, thêm thư mục, đổi tên nguyên khối, append và flush, ACL chỉ lưu và trả lại |
| D. Bảo vệ data của Blob | Soft delete và khôi phục cho blob, container. Versioning. Legal hold và hạn giữ, có chặn thật. Hạn tự xóa (expiry) |
| E. Phần nhỏ | Static website ở cổng `WEB_PORT`, mặc định `10005`, copy page blob tăng dần, đăng nhập Entra và khóa ủy quyền cho Queue |

## Đề nghị không làm

| Phần | Vì sao |
|---|---|
| SMB, NFS, SFTP | Giao thức mạng khác hẳn, mỗi cái là một dự án riêng |
| Mã hóa bằng khóa của khách | Vẫn từ chối rõ ràng. Làm sai là mất data không cứu được |
| Copy từ server khác | Cho client bắt server tải URL bất kỳ là lỗ hổng vào mạng nội bộ |
| Query nội dung (SQL trên CSV, JSON) | Phải viết một bộ xử lý SQL, ít app dùng |
| Object replication, change feed | Tính năng giữa nhiều account hoặc chạy nền |
| Container_Rename, CreateSession, GetLayout, danh sách dạng Arrow | API mới, cần tra thêm mức dùng thật. Vẫn từ chối rõ ràng |

## Thiết kế chung cho cả đợt

- **Chỉ một lần đổi database** (phiên bản 2 lên 3) cho toàn bộ B, C, D, thay vì mỗi phần một lần. Không phát hành bản giữa chừng.
- **Data Lake dùng chung bảng với Blob.** Thư mục là blob rỗng có `hdi_isfolder`, như Azure trả về qua Blob API. Append chưa flush dùng bảng `blocks` sẵn có. Đổi tên thư mục là một transaction trên mọi tên bên trong, nên thư mục rất lớn sẽ chậm.
- **Soft delete và hạn tự xóa** nghĩa là có thêm việc xóa theo thời gian. Quy tắc của repo cấm quét tìm nội dung thừa. Cách giữ đúng quy tắc: chỉ xóa bản ghi có hạn do người dùng đặt, trong transaction, rồi nội dung mới được giải phóng như xóa thường. `AGENTS.md` cập nhật theo.
- **Versioning, soft delete, legal hold mặc định tắt**, nên app hiện tại không đổi hành vi.

## Đã đo trước khi viết code

- **Data Lake không có cổng riêng.** Ngày 25/12/2026, cho `Azure.Storage.Files.DataLake` 12 gọi vào một địa chỉ `127.0.0.1` và ghi lại request: tạo và xóa file system, đọc file, metadata, lease, expiry đều đi bằng **API Blob**, còn thư mục, append, flush, rename, ACL đi bằng API Data Lake, tất cả vào cùng cổng. Cổng riêng chỉ hiểu Data Lake sẽ hỏng.
- **Kho phiên bản 2 đã được giữ lại** trước khi đổi cấu trúc: `Fixtures/store-version-2.zip` và image `fileblobemulator:schema2`.

## Database phiên bản 3

Một danh sách lệnh dùng cho cả bốn database, chạy cho kho mới lẫn kho cũ. Lệnh của phiên bản 1 và 2 giữ nguyên.

| Bảng | Thay đổi |
|---|---|
| `containers` | Thêm `expires`. Có giá trị nghĩa là đã xóa mềm. Tên đổi thành `<tên>~<mã lần xóa>`, nên tạo lại container cùng tên được ngay |
| `blobs` | Thêm `expires` (lúc bị xóa hẳn) và `protected_until` (hạn giữ, legal hold là vô hạn). Index theo `expires` |
| `shares` | Mới. Khóa `(name, snapshot)` |
| `share_items` | Mới. Khóa `(share_id, item_id)`, `parent` là `item_id`, nên snapshot của share là chép dòng mà không phải tính lại thư mục cha |
| `share_extents` | Mới. Khóa ngoại tới `chunks`, nên quên kiểm tra tham chiếu thì lệnh ghi lỗi thay vì mất data |
| `share_permissions` | Mới |

Bản giữ lại của blob nằm trong chính bảng `blobs`, phân biệt bằng cột `snapshot`. Mọi khóa đều đứng **sau** blob gốc `~`, nên truy vấn cũ không thấy chúng:

| Khóa | Nghĩa |
|---|---|
| `~v<version id>` | Phiên bản cũ |
| `~d<giờ xóa>` | Blob đã xóa mềm |
| `~s<snapshot>` | Snapshot đã xóa mềm, hoặc bản bị ghi đè |
| `~w<version id>` | Phiên bản cũ đã xóa mềm |

Mọi chỗ ghi đè hay xóa blob đi qua một lớp chung (`BlobRetention`), kể cả Data Lake và việc dọn theo hạn.

Versioning và soft delete của container không có trong API service properties, nên là biến môi trường: `BLOB_VERSIONING`, `CONTAINER_RETENTION_DAYS`.

## Thứ tự

| Đợt | Nội dung | Xong khi |
|---|---|---|
| 1 | A: header không hiểu thì từ chối | Mọi header trong mô tả API được hiểu hoặc bị từ chối, năm công cụ trong `tests/clients` đạt |
| 2 | Database phiên bản 3, định nghĩa tham chiếu chunk chung | Kho cũ nâng cấp được trên bốn database |
| 3 | B: Azure Files | Test bằng gói cũ và gói mới đạt |
| 4 | C: Data Lake | Test bằng `Azure.Storage.Files.DataLake`, đọc chéo với Blob |
| 5 | D: bảo vệ data của Blob | Xóa rồi khôi phục khớp nội dung, legal hold chặn được xóa và ghi đè |
| 6 | E và tài liệu, Docker, `tests/clients` | Tất cả đạt trên bốn database và S3 |

Trang web quản lý File và Data Lake để đợt sau.

---

# Chi tiết phần B: Azure Files

### Mục tiêu

App dùng `Microsoft.Azure.Storage.File` hoặc `Azure.Storage.Files.Shares` kết nối được vào server này, data an toàn như Blob.

| Gói | Tình trạng (tra trên NuGet 25/12/2026) |
|---|---|
| `Microsoft.Azure.Storage.File` 11.2.3 | Ra 04/2021, Microsoft ngừng hỗ trợ từ 31/3/2023 |
| `Azure.Storage.Files.Shares` | Gói thay thế, đang được phát triển |

Hai gói gọi cùng một REST API ở hai phiên bản khác nhau. Server hỗ trợ API đó, và test bằng cả hai gói.

**Không làm:** SMB và NFS, nên không mount thành ổ đĩa được. Không làm soft delete và Data Lake.

### Phạm vi

| Nhóm | Có |
|---|---|
| Service | Liệt kê share, cấu hình service và CORS |
| Share | Tạo, xóa, thuộc tính, metadata, quota, thống kê, stored access policy, snapshot |
| Thư mục | Tạo, xóa (chỉ khi trống), thuộc tính, metadata, liệt kê có phân trang và tiền tố |
| File | Tạo với kích thước cố định, ghi và xóa theo range, đọc theo range, đổi kích thước, thuộc tính, metadata, liệt kê range, copy, xóa |
| Quyền và thuộc tính SMB | Lưu và trả lại đúng giá trị (SDDL, attributes, thời gian), **không áp dụng** để chặn truy cập |
| Handle | Danh sách luôn trống, đóng handle trả về 0, vì không có SMB |
| Chỉ gói mới dùng | Lease của share và file, đổi tên file và thư mục |
| Kết nối | Account key, account SAS, SAS của share và file |

Header chưa hỗ trợ mà làm đổi nghĩa request thì bị từ chối, giống các service khác.

### Thiết kế

- **Cổng:** `FILE_PORTS`, mặc định `10004`, vì `10003` là trang web. Connection string cần thêm `FileEndpoint=http://127.0.0.1:10004/<account>`. Dạng ngắn `UseDevelopmentStorage=true` dự kiến không dùng được cho File, bước 1 sẽ kiểm.
- **Code:** thư mục `File/` với cùng khung như `Queue/` (operation table, protocol, repository). Dùng lại dispatcher, xác thực, điều kiện, CORS và nơi lưu nội dung.
- **Nội dung:** ghi range tạo chunk mới rồi thay extent trong transaction, như page blob. Không sửa nội dung cũ tại chỗ.
- **Tên:** không phân biệt hoa thường nhưng giữ cách viết gốc, đúng như Azure Files.

| Bảng mới | Giữ gì |
|---|---|
| `shares` | Share và snapshot của nó |
| `share_items` | File và thư mục, trỏ tới thư mục cha, nên đổi tên thư mục chỉ sửa một dòng |
| `share_extents` | Range của file, trỏ tới chunk |
| `share_permissions` | Chuỗi SDDL theo khóa |

### Rủi ro với data, quan trọng nhất

1. **Chunk có thêm một nơi tham chiếu.** Hiện chỉ `extents` và `blocks` giữ chunk. Chỗ nào quyết định xóa chunk mà quên `share_extents` thì **mất data**. Cách làm: gom các bảng tham chiếu vào một định nghĩa duy nhất, mọi chỗ xóa, khôi phục và `verify` đều dùng nó. Test: blob và file dùng chung thao tác xóa, tắt đột ngột, khởi động lại, `verify` sạch.
2. **Đổi cấu trúc database, phiên bản 2 lên 3**, chung một lần cho cả kế hoạch, cần migration cho SQLite, PostgreSQL, SQL Server và MySQL. Chỉ thêm bảng, không sửa bảng cũ. Sau khi nâng cấp, **bản server cũ không mở được kho đó nữa**, nên phải sao lưu trước, gồm cả volume `storage-data` đang chạy.
3. **Snapshot share lớn** phải chép dòng của mọi file trong một transaction, có thể chậm. Nội dung không bị chép.

### Các bước

| Bước | Nội dung | Xong khi |
|---|---|---|
| 1. Thử đường đi | Hai SDK gọi vào cổng mới bằng account key, tạo và liệt kê share | Biết chắc cách kết nối của gói cũ |
| 2. Lưu trữ | Bảng mới, migration, định nghĩa tham chiếu chunk chung | Kho phiên bản 2 nâng cấp được, test xóa và tắt đột ngột đạt |
| 3. Share và thư mục | Toàn bộ thao tác | Test bằng cả hai SDK đạt |
| 4. File | Range, đọc, đổi kích thước, copy | File lớn khớp nội dung, ghi chồng range đúng |
| 5. SAS, snapshot, lease, đổi tên | Phần còn lại | Test quyền từng loại SAS đạt |
| 6. Kiểm và tài liệu | Bốn database, S3, Docker, `tests/clients`, hai README, AGENTS.md | Tất cả đạt |

**Gói cũ trong test:** kéo theo phiên bản cũ của các thư viện khác, có thể có cảnh báo bảo mật. Chỉ nằm trong project test, không vào image. Sẽ ghim bản đã vá nếu có cảnh báo.

**Nhánh cho cả kế hoạch:** `feat/all-storage-services`, tách từ `feat/storage-ui` vì phần UI chưa vào `master`.

### Đã chọn mặc định, anh đổi được

1. Trang web chưa quản lý file share trong đợt này.
2. Lease và đổi tên làm luôn, dù gói cũ không có.
3. Hard link, symbolic link và tra theo file ID chỉ dành cho share NFS, nên bị từ chối.
