# Nhiều kho, người dùng và phân quyền

Trạng thái: **đã duyệt ngày 30/12/2026** cùng với bản mẫu giao diện, đã làm xong trên nhánh `feat/accounts-and-permissions`. Viết ngày 30/12/2026 trên nền v1.3.0.

## Anh đã chọn (30/12/2026)

| Câu hỏi | Trả lời |
|---|---|
| Loại account | Cả hai: nhiều kho tách biệt, và người dùng có quyền riêng trong kho |
| Cách làm | Làm chung một đợt, plan chia giai đoạn |
| Đăng nhập trang web | Tên và mật khẩu |
| Mức quyền | Từng container, share, queue, table, kèm cả kho và phần đầu tên |
| Vai trò | Xem, Ghi, Quản lý, Admin server |

## Khái niệm

- **Kho** (storage account): data tách biệt, hai kho có thể có container trùng tên. Kho trong `BLOB_ACCOUNT_NAME` là kho chính, luôn có.
- **Người dùng:** có mật khẩu để vào trang web. Một app là người dùng không có mật khẩu.
- **Khóa:** thuộc một kho và một người dùng, mang quyền của người đó. Mỗi khóa có tên riêng, tên đó là `AccountName` trong connection string. Khóa không thuộc người dùng nào là khóa toàn quyền của kho, như trên Azure.
- **Quyền:** ai, vai trò gì, ở kho nào, dịch vụ nào, tên nào (`*`, `invoices`, `project-a-*`).
- **Khóa gốc:** `BLOB_ACCOUNT_KEY` vẫn là Admin server, để không bao giờ bị khóa ngoài.

| Vai trò | Được làm |
|---|---|
| Xem | Liệt kê, đọc, tải, đọc tag |
| Ghi | Thêm: tạo, sửa, xóa file, thư mục, message, dòng của table, đổi tên, snapshot |
| Quản lý | Thêm: tạo và xóa container khớp với tên được cấp, public, access policy, metadata, legal hold |
| Admin server | Mọi kho, tạo kho, người dùng, quyền, chạy Migrate, chọn bucket S3 |

## Đã kiểm trước khi viết

Bản tạm nhận thêm một tên client, `AccountName=app1` trong khi kho là `store1`:

| Kiểu địa chỉ | Kết quả |
|---|---|
| Mỗi service một cổng | .NET, Python, Node, Go, Azure CLI đều đạt |
| Một tên miền, chia theo path | .NET, Python, Go đạt. Azure CLI đạt tới Data Lake, giới hạn đã ghi trong README. Node đạt với tên kho, chưa thử với tên app |

Chưa thử: kiểu mỗi service một tên miền con, Storage Explorer, SDK cũ.

## Thiết kế

### Quyền chỉ quyết định ở một chỗ
- `Grant` mang danh sách quyền thay cho cờ toàn quyền. `RequestAuthenticator` so với chữ cái quyền đã có sẵn trong bảng thao tác, không viết danh sách thao tác thứ hai cho vai trò.
- Thao tác chỉ khóa toàn quyền làm được (`AccountSas` rỗng, trừ batch) thì cần vai trò Quản lý.
- Nguồn copy, nguồn đổi tên và từng phần của batch phải kiểm lại quyền của người gọi. Hôm nay `outer.CoversAccount` cho qua hết.
- Danh sách container, share, queue, table và tìm theo tag trên cả kho phải lọc theo quyền, phân trang vẫn đúng.
- SAS ký bằng khóa của người dùng không bao giờ rộng hơn quyền của người đó, kiểm lúc dùng chứ không phải lúc tạo. Đổi quyền là có tác dụng ngay.
- `CreateIfNotExists` trên container đã có và được cấp quyền Ghi trả 409 như đã tồn tại, không phải 403, để app không hỏng.

### Entra token
Server không kiểm chữ ký của token, nên ai cũng tự làm được một token toàn quyền. Hiện mặc định bật khi không dùng gateway. Khi đã có người dùng thì mặc định tắt, chỉ `ENTRA_TOKENS=true` mới bật lại.

### Tìm kho của một request
- Mỗi service một cổng: kho ở trong path, như hiện tại.
- Mỗi service một tên miền con: kho là phần đầu của tên.
- Một tên miền, theo path: địa chỉ không có kho, nên tên trong chữ ký quyết định. SAS không nói tên thì thử chữ ký với các khóa. Không có chữ ký (public) thì là kho chính. **Container public của kho khác không xem được bằng kiểu này.**
- Tên khóa và tên kho dùng chung một không gian tên, 3 đến 24 chữ thường và số, không có dấu `-` để không lẫn với đuôi `-file`.

### Database, phiên bản 5
- Bảng mới: `stores`, `users`, `access_keys`, `permissions`. Thêm vào `StoreTables.cs` để có trong backup.
- Container của kho phụ lưu tên dạng `kho2/invoices`. Tên container không được có `/` nên không lẫn với kho chính. Data cũ giữ nguyên, không phải dựng lại bảng. Đã loại: thêm cột kho vào ràng buộc UNIQUE, vì SQLite phải dựng lại bảng đang có data và khóa ngoại.
- Mọi truy vấn theo tên đi qua một kiểu dữ liệu có kho trong đó, để code quên kho thì không build được.
- S3: object của kho phụ nằm trong thư mục riêng, kho chính giữ nguyên. Bucket riêng từng container vẫn dùng được.
- Nâng cấp một chiều.

### Bí mật
- Mật khẩu: PBKDF2 có sẵn trong .NET, không lưu bản gốc. Sai nhiều lần thì phải chờ.
- Khóa: chữ ký HMAC cần khóa gốc nên không băm được. Lưu dạng mã hóa AES-GCM, khóa mã hóa được bọc bằng `BLOB_ACCOUNT_KEY`. Đổi khóa gốc thì đặt khóa cũ vào `BLOB_ACCOUNT_KEY2` một lần. Mất khóa gốc thì phải tạo lại khóa của app, data không mất.
- Khóa chỉ hiện một lần lúc tạo.

### Trang web
- Đăng nhập bằng tên và mật khẩu, hoặc khóa gốc như hiện nay. Tự đổi mật khẩu.
- Chọn kho ở góc trái, chỉ hiện kho và mục mình có quyền, ẩn nút không được dùng. Server vẫn là nơi quyết định.
- Mục mới cho Admin: Kho, Người dùng, Quyền. Người dùng tự tạo và thu hồi khóa của mình.
- Đổi quyền, đổi mật khẩu hoặc khóa tài khoản có tác dụng ngay với phiên đang mở.
- Xóa kho chỉ khi kho đã trống.

## Các giai đoạn

1. **Nền:** database phiên bản 5, kho trong mọi truy vấn, backup, restore, verify, nâng cấp từ bản cũ.
2. **Quyền:** `Grant` mới, khóa của app, lọc danh sách, SAS, copy, batch, Entra, tìm kho theo cả ba kiểu địa chỉ.
3. **Bản mẫu giao diện:** [đã duyệt](designs/261230-accounts-ui-prototype.html).
4. **Trang web và API quản trị.**
5. **Kiểm và tài liệu:** xem dưới, cập nhật README, DOCKER_HUB_README, AGENTS.

Mỗi giai đoạn là một commit riêng khi anh cho commit, và chỉ phát hành khi đủ cả năm.

## Kiểm

- Bảng kiểm tự sinh: mọi thao tác trong bảng, nhân với mọi vai trò, trong và ngoài phạm vi. Thao tác mới mà chưa có kết quả mong đợi thì test đỏ.
- Rò rỉ giữa kho: mỗi thao tác thử với container trùng tên ở hai kho.
- Đường vòng: copy, rename, batch, SAS, snapshot, tìm theo tag, container đã xóa mềm, session cũ sau khi thu hồi quyền.
- Nâng cấp từ kho v1.3.0 có data trên bốn database, S3 và ổ cứng. Backup, restore.
- Năm client trong `tests/clients` bằng khóa của app, ở cả ba kiểu địa chỉ.
- Soát độc lập phần quyền trước khi giao.

## Khác với thiết kế ban đầu

- Khóa của app được mã hóa thẳng bằng khóa dẫn xuất từ `BLOB_ACCOUNT_KEY`, không có thêm một lớp khóa bọc.
- Tên kho, khóa và người dùng dài 3 đến 24 ký tự và phải bắt đầu bằng chữ cái.
- Static website chỉ có ở kho chính, vì cổng đó không cho biết kho.
- Link SAS người dùng tạo trên trang web được ký bằng khóa dẫn xuất riêng của người đó. Tắt người dùng hoặc bỏ quyền thì link hỏng ngay. Đổi mật khẩu không ảnh hưởng tới link và khóa.
- Cài đặt chung của một service (CORS, soft delete) cần vai trò Manager trên cả kho.
- Quyền được kiểm lại khi thân request đã tới đủ, vì client có thể gửi chậm tùy ý.
- Trang web gửi kèm tên người đang hiện (`X-Page-User`), vì mọi cửa sổ của trình duyệt dùng chung một phiên.

## Không làm trong đợt này

SSO, nhóm người dùng, quyền tới thư mục, tự chọn từng quyền, hạn mức dung lượng, nhật ký ai làm gì, chuyển container giữa hai kho (dùng được công cụ migration).
