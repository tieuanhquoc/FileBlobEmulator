# Kế hoạch: S3 theo container, thư mục, và nhiều bucket

Ngày: 2026-12-28. Trạng thái: **đã làm xong trong code**, chưa commit. Cách dùng hiện tại nằm trong `README.md`.

## Mục tiêu

1. Mở bucket ra là thấy container, thư mục và tên file.
2. Dùng chung một bucket mặc định, hoặc gán container vào bucket riêng. Một project dùng được nhiều bucket.
3. Không nới lỏng cách ghi hiện tại: object không bao giờ bị sửa, chỉ bị xóa sau khi database đã bỏ tham chiếu cuối.

Chỉ áp dụng cho `CONTENT_STORE=s3`. Kho trên ổ cứng giữ nguyên cách lưu.

## Hiện có gì

Đã đọc trong code ngày 28/12/2026:

- Mọi object nằm ở `<S3_PREFIX>/chunks/<id>`. Tên được tính từ id, database không ghi object nằm ở đâu.
- `chunks` chỉ có `id` và `length`. `pending_deletes` chỉ có `chunk_id`.
- Nơi ghi nội dung đều biết tên blob, nhưng không truyền xuống tầng lưu trữ.
- Copy, snapshot và đổi tên chỉ thêm tham chiếu, không chép nội dung.
- Mỗi block, mỗi lần ghi page blob, append blob và file share là một object.

## Cách đặt tên

```
<bucket>/<S3_PREFIX>/
├── store.id
├── invoices/                                                          container
│   └── 2026/12/
│       ├── hoadon-01.pdf~3f2a9c4e8b7d4f1a9e6c5b2d8a7f0e13         tải lên một lần
│       └── video.mp4~parts/9b1d7e5f2c8a4b6d8e3f1a7c5d9b2e40       tải lên theo nhiều phần
├── _shares/tai-lieu/bao-cao.docx~parts/<id>
└── chunks/<id>                                                        data cũ, giữ nguyên chỗ
```

- **Mã 32 ký tự ở cuối** làm mọi tên là duy nhất. Ghi đè tạo object mới, bản cũ còn nguyên cho tới khi không ai dùng. Nó cũng tránh việc blob `a` và blob `a/b` tranh nhau một chỗ ở các S3 lưu bằng thư mục thật.
- **`_shares/`** không trùng container nào, vì tên container không có dấu gạch dưới. Container tên `chunks` thì hợp lệ, nên không bao giờ nhận ra data cũ bằng tên thư mục đó. Ở cả hai cách đặt tên, id là 32 ký tự cuối.
- **Ký tự gây rắc rối** (`%`, `\`, ký tự điều khiển, đoạn rỗng, `.`, `..`) được thay bằng `_`. Không cần đọc ngược lại được, vì mã đã làm tên là duy nhất. Tiếng Việt giữ nguyên.
- **Tên dài bị cắt** ở ranh giới ký tự UTF-8: cả khóa tối đa 1024 byte, mỗi đoạn dưới 255 byte.
- Tên object **chỉ để người xem**. Tên thật nằm trong database.

## Gán bucket

Anh Quốc chốt ngày 28/12/2026: chọn trên trang web, gõ tên bucket, đổi được cho file mới, dùng chung một địa chỉ S3 và một cặp khóa.

- `S3_BUCKET` là bucket mặc định. Container không chọn gì thì vào đó, kể cả container tạo bằng SDK.
- Trên trang web có ô **Bucket** khi tạo container và trong **Details** của container. Gõ tên bucket có sẵn, hoặc chọn lại bucket đã dùng. Server không tạo bucket.
- Trước khi nhận, server ghi, đọc và xóa thử một object, kiểm bucket không thuộc kho khác, rồi ghi `store.id`. Hỏng thì báo lỗi và không đổi gì.
- Đổi bucket chỉ áp dụng cho nội dung ghi sau đó. File cũ ở lại bucket cũ và vẫn đọc được. Không cần khởi động lại.
- Kho trên ổ cứng không hiện ô này.
- File share luôn vào bucket mặc định, vì trang web chưa quản lý file share.
- Lựa chọn không nằm trong backup. `restore` đưa mọi thứ vào bucket mặc định của kho mới, vì các bucket cũ còn thuộc kho gốc.

## Database

Schema 3 lên 4, cho cả bốn loại. Mọi thay đổi bảng nằm trong một lần nâng cấp:

| Bảng | Thay đổi |
|---|---|
| `content_places` (mới) | `id`, `bucket`, `prefix`. Mỗi bucket từng dùng là một dòng |
| `containers` | Thêm `place_id`, trống nghĩa là bucket mặc định |
| `chunks` | Thêm `place_id` và `object_key`, đều có thể trống |
| `pending_deletes` | Thêm hai cột như trên, vì dòng trong `chunks` đã bị xóa lúc đó |

- **Data cũ gắn với bucket lúc nâng cấp.** Nâng cấp ghi bucket và prefix hiện tại thành nơi đầu tiên. Dòng có `object_key` trống luôn được tìm ở nơi đó, không theo cài đặt hiện tại. Nếu không, đổi `S3_BUCKET` sang một bucket trống sẽ làm mọi data cũ trông như đã mất, và lệnh xóa đi nhầm bucket.
- Id vẫn là khóa chính của `chunks`, nên các bảng tham chiếu không đổi.
- Nâng cấp phải chạy lại được khi bị ngắt giữa chừng. MySQL tự commit từng lệnh đổi bảng, nên mỗi bước phải kiểm xem đã làm chưa.
- **Nâng cấp là một chiều:** image cũ không mở lại được. Cần `backup` trước.

### Quy tắc khi khởi động

| Bucket | Xử lý |
|---|---|
| Đã biết, `store.id` đúng | Dùng |
| Đã biết, thiếu hoặc sai `store.id`, còn nội dung | Từ chối khởi động |
| Mới, trống dưới prefix | Ghi `store.id`, rồi ghi vào database, rồi mới ghi nội dung |
| Mới, có dữ liệu của người khác dưới prefix | Từ chối khởi động |
| Không phải mặc định, không container nào chọn và không còn nội dung nào | Quên đi, để xóa được bucket của project đã xong |

## Các phần phải sửa

Id và vị trí đi cùng nhau trong **một kiểu bắt buộc**, không có tham số tùy chọn. Lý do: S3 báo thành công cả khi xóa một khóa không tồn tại, nên chỗ nào quên vị trí sẽ để lại rác mà không có lỗi. Với kiểu bắt buộc, trình biên dịch chỉ ra mọi chỗ.

| Phần | Việc |
|---|---|
| `IContentStore`, `ChunkStore` | Ghi nhận thêm nơi đặt và trả về vị trí. Đọc, xóa, `DiscardAsync` và `PostponeAsync` dùng vị trí |
| `S3Bucket`, `S3ContentStore`, `S3Upload` | Nhiều bucket, tên mới, dọn upload hỏng đúng chỗ |
| `WriteDb.RegisterChunk`, `ReleaseChunks` | Lưu vị trí, chuyển vị trí sang `pending_deletes` |
| `ContentTransfer` | Lấy container và đường dẫn từ request. Nơi gọi chỉ báo là cả file hay một phần |
| `Blob/`, `Share/` | Đọc vị trí cùng với extent |
| `ReleasedChunks` | Xóa theo vị trí đã lưu |
| `StoreVerification` | So cả bucket và khóa, không chỉ id. Bỏ qua thư mục con có `store.id` riêng, vì đó là kho khác trong cùng bucket. Nếu không, nó sẽ báo data của kho khác là không dùng |
| `StoreBackup` | Đọc theo vị trí. Định dạng backup không đổi. Vị trí và `content_places` cố ý không nằm trong backup, test so bảng phải ghi rõ điều này |
| `StoreRestore` | Đọc extent, block và file share trong backup trước, để biết tên khi chép nội dung |
| `Ui/` | API đọc và đổi bucket của container, chỉ cho phiên đã đăng nhập |
| Trang web | Ô Bucket khi tạo container và trong Details, cột Bucket ở danh sách |

## Hành vi cần biết

- **Không phải file nào cũng mở thẳng được từ S3.** File trong file share, file tải lên qua Data Lake và file mà SDK chia block luôn nằm trong thư mục `~parts`, kể cả khi nhỏ. Muốn lấy file hoàn chỉnh thì tải qua server.
- **Đổi tên, di chuyển, copy, snapshot:** dùng chung object gốc, ở đường dẫn và bucket cũ. Vì vậy trước khi xóa bucket của một project, `verify` phải cho biết không còn ai dùng.
- **Data cũ** đọc bình thường ở `chunks/`. Muốn có tên mới thì `backup` rồi `restore` sang kho trống.
- **Mọi bucket dùng chung endpoint, region và khóa.** Chia bucket để sắp xếp, không phải để phân quyền: ai có account key đều đọc được mọi container.
- **Chép bucket sang nơi khác rồi đổi `S3_BUCKET` không phải là cách chuyển kho.** Dùng `backup` và `restore`.
- **Ai xem được bucket sẽ thấy tên file.** Trước đây chỉ thấy id.
- **Vẫn phải backup database**, và không sửa, đổi tên hay xóa object trực tiếp trên S3.

## Không làm

- Ghi đúng tên blob không có mã: ghi đè sẽ phá snapshot và phiên bản cũ, và đứt giữa chừng có thể mất data.
- Chép lại object khi đổi tên, hoặc khi copy sang container ở bucket khác. Có thể thêm sau nếu cần tách hẳn các project.
- Đọc file mà người khác tự bỏ vào bucket. Việc đó thuộc về `StorageMigrator`.
- Khóa S3 hoặc endpoint riêng cho từng bucket.
- Ghép các phần của file lớn thành một object.
- Chuyển file cũ sang bucket mới khi đổi bucket.

## Các bước

1. Tạo kho mẫu bằng code `master` hiện tại: ổ cứng với SQLite, và S3 với PostgreSQL. Dùng để test nâng cấp.
2. Toàn bộ thay đổi bảng của schema 4 và kiểu id kèm vị trí, chưa đổi tên object. Chạy toàn bộ test.
3. Cách đặt tên mới.
4. Nhiều bucket, các quy tắc khi khởi động, API và trang web.
5. `verify`, `backup`, `restore`.
6. README, trang Docker Hub, `AGENTS.md`, `compose.sample.yml`.

## Kiểm thế nào

- Nâng cấp kho schema 1, 2, 3, và kho S3 với PostgreSQL do `master` tạo: mọi blob cũ đọc được, ghi mới có tên mới.
- Tắt đột ngột lúc đang ghi, ghi đè và xóa: không mất blob đã xác nhận.
- Tên khó: tiếng Việt, `a%20b`, `a//b`, `..`, 1024 ký tự, blob `a` cùng với `a/b`.
- Đổi `S3_BUCKET`, đổi bucket của container: file cũ đọc được, xóa được ở bucket cũ.
- Ngắt giữa lúc nâng cấp trên từng loại database, và giữa lúc thêm bucket mới. Lần khởi động sau phải làm tiếp được.
- Bucket đã bỏ và trống không chặn khởi động. Bucket đã bỏ nhưng còn nội dung mà mất thì chặn.
- Hai kho trong cùng bucket, khác prefix, kể cả prefix lồng nhau: `verify` của kho này không báo data của kho kia.
- Sau khi xóa hết blob, bucket không còn object nào ngoài `store.id`.
- Hai kho trỏ vào cùng bucket và prefix: kho thứ hai bị từ chối.
- Gõ bucket không tồn tại, không có quyền ghi, hoặc của kho khác: bị từ chối, container giữ bucket cũ.
- Test trên trình duyệt cho ô Bucket.
- Backup từ S3 sang ổ cứng và ngược lại.
- Toàn bộ test trên SQLite, PostgreSQL, MySQL, SQL Server, và S3 với SQLite, S3 với PostgreSQL. S3 là một container nhỏ, tạm thời, xong thì xóa.

AWS thật chưa có để thử.
