# Kế hoạch: giao diện quản lý storage bằng React và Untitled UI

Ngày: 2026-12-25. Nhánh: `feat/storage-ui`, tách từ nhánh của PR 6 vì PR đó chưa merge. Trạng thái: **đã làm xong ngày 25/12/2026, chưa commit, CI trên GitHub chưa chạy**.

> Đổi sau khi duyệt (25/12/2026, user chọn): dùng component, màu và font của **Untitled UI React** thay cho `twenty-ui`, thu dòng bảng còn khoảng 40px. Bố cục và chức năng giữ như bản mẫu.

## Mục tiêu

- Mở trình duyệt là quản lý được Blob, Queue và Table, không cần cài Storage Explorer.
- Phong cách Untitled UI, dòng bảng gọn, có giao diện sáng và tối.
- Vẫn một container. Node chỉ cần lúc build.
- Không thêm đường đọc ghi data mới: UI đi qua đúng code xử lý API đang có.

**Không làm:** quản lý nhiều server hoặc Azure thật, nhiều người dùng với quyền khác nhau, biểu đồ thống kê, sửa file ngay trên trình duyệt.

## Điều đã tra

| Điều | Kết quả (25/12/2026) |
|---|---|
| Untitled UI React | Repo `untitleduico/react`, giấy phép **MIT**, mã nguồn chép thẳng vào project, giữ thông báo bản quyền. Chỉ dùng phần trong repo này, không dùng bản PRO |
| Có sẵn | Bảng, sidebar, modal, panel trượt, upload, tab, dropdown, input, checkbox, badge, tooltip, trạng thái trống, nền tối |
| Không có | Menu tìm nhanh ⌘K và breadcrumb dạng riêng. Tự viết bằng React Aria và màu của bộ này |
| Nền kỹ thuật | React 19, Tailwind CSS 4, React Aria |
| `twenty-ui` 2.75.0 (đã bỏ) | MIT nhưng không có bảng dữ liệu và sidebar |

## Kiến trúc

UI nằm ở cổng riêng, mặc định `10003`, đổi hoặc tắt bằng `UI_PORT` (`off` là tắt). Cổng này phục vụ ba thứ:

| Đường dẫn | Việc |
|---|---|
| `/` | File tĩnh của React |
| `/api/session`, `/api/sas` | Đăng nhập, đăng xuất, ký link SAS |
| `/api/blob/…`, `/api/queue/…`, `/api/table/…` | Bỏ tiền tố rồi đưa vào `StorageDispatcher` như request thường |

**Vì sao đi qua cùng một cổng:** trình duyệt không phải biết cổng 10000 đã được map ra số nào, và không cần cấu hình CORS trong kho của người dùng.

**Đăng nhập (đổi so với đề xuất trước):** em từng nói server cấp SAS cho trình duyệt. Account SAS không đọc hay sửa được quyền truy cập của container, nên không đủ. Thay vào đó:
1. Người dùng dán account key hoặc connection string.
2. Server kiểm key và đặt cookie phiên `HttpOnly`, `SameSite=Strict`. Phiên nằm trong RAM, khởi động lại server là hết.
3. Request ở cổng UI có phiên hợp lệ được truyền `Grant` của account key vào `RequestAuthenticator`, qua tham số `outer` đã có. Nơi quyết định quyền vẫn chỉ là một.

JavaScript trong trang không giữ key sau khi đăng nhập.

## Bảo mật

| Rủi ro | Cách chặn |
|---|---|
| Blob là file HTML chứa script, mở ra chạy với quyền của UI | Mọi nội dung blob ở cổng UI có `Content-Security-Policy: sandbox` và `nosniff`. Xem trước chỉ cho ảnh, văn bản và JSON |
| Trang khác trên `localhost` gửi lệnh nhờ cookie, vì `SameSite` không phân biệt cổng | Từ chối request có phiên mà `Sec-Fetch-Site` hoặc `Origin` không phải chính UI. Cổng UI không trả lời CORS |
| Cookie của hai server trên cùng máy đè nhau | Tên cookie có số cổng |
| Key đi qua mạng không mã hóa | README yêu cầu HTTPS khi mở ra ngoài máy, trang đăng nhập cảnh báo nếu là HTTP và không phải localhost |
| UI gọi ra ngoài | Font Inter đóng gói sẵn, CSP chỉ cho nguồn của chính server |

## Màn hình

Bản mẫu bấm được, dữ liệu giả: [designs/261225-storage-ui-prototype.html](designs/261225-storage-ui-prototype.html). Bản mẫu là chuẩn cho bố cục và hành vi, không còn là chuẩn cho màu và kích thước. Bản mẫu có thêm trang Connection (địa chỉ và connection string) và tìm nhanh bằng ⌘K.

Sidebar trái, bảng ở giữa, panel chi tiết trượt bên phải.

| Màn hình | Có gì |
|---|---|
| Đăng nhập | Dán key hoặc connection string |
| Containers | Danh sách, tạo, xóa, quyền public |
| Blobs | Duyệt theo thư mục, tìm theo tiền tố, kéo thả để upload có tiến độ và nút hủy, tải về, xóa nhiều, xem trước, metadata, tags, snapshot, tạo link SAS |
| Queues | Danh sách, xem message (không lấy ra khỏi queue), thêm, xóa hết |
| Tables | Danh sách, bảng entity, lọc `$filter`, thêm, sửa, xóa, giữ đúng kiểu dữ liệu |

- Danh sách tải theo trang và chỉ vẽ dòng đang thấy, để container lớn không làm treo trình duyệt.
- Mọi lệnh xóa hỏi lại. Xóa container hoặc table phải gõ tên.
- Mọi màn hình có đủ trạng thái đang tải, trống và lỗi. Dùng được bằng bàn phím.
- Link SAS cho người khác do server ký, vì trình duyệt không có key. Người dùng nhập địa chỉ công khai nếu cổng Blob được map khác.

## Công nghệ

`src/web/storage-ui`: React 19, TypeScript, Vite, Tailwind CSS 4, component chép từ Untitled UI, React Aria, Azure SDK cho JavaScript. pnpm và Node ghim theo project.

`dotnet build` và bộ test hiện tại **không cần Node**. Chưa build UI thì cổng 10003 hiện hướng dẫn. Dockerfile gốc thêm một bước build bằng image Node, image cuối không có Node.

## Các bước

| Bước | Nội dung | Xong khi |
|---|---|---|
| 1. Thử đường đi | Cổng UI, phiên, chuyển tiếp. Azure SDK trong trình duyệt gọi được cả ba service qua tiền tố | Test phiên, request từ trang khác, CSP đều đạt |
| 2. Khung và phong cách | Sidebar, bảng, panel, sáng và tối, màn hình Containers chạy thật | Khớp bản mẫu đã duyệt, gửi ảnh chụp để anh so |
| 3. Blob | Toàn bộ màn hình Blobs | Upload file lớn, hủy, tải về khớp nội dung |
| 4. Queue và Table | Hai màn hình còn lại | Mọi kiểu dữ liệu của Table giữ nguyên sau khi sửa |
| 5. Đóng gói | Dockerfile, CI, README, DOCKER_HUB_README, AGENTS.md | Container mới chạy được UI, CI đạt |

**Test:** phía server viết trong bộ test hiện có. Phía UI dùng Vitest cho logic và Playwright cho luồng chính, chạy với server thật.

**CI:** thêm job cho UI và CodeQL cho JavaScript. Chỉ dùng action của GitHub, pnpm lấy qua corepack, đúng giới hạn vừa đặt cho repo.

## Rủi ro

- Azure SDK cho JavaScript có thể không chạy đúng với đường dẫn có tiền tố. Bước 1 trả lời điều này trước khi làm giao diện. Nếu hỏng, UI tự gọi REST ở phần đó.
- Component Untitled UI nằm trong repo nên không tự cập nhật. Để riêng một thư mục, ghi commit gốc và các chỗ đã sửa.
- Trang tải nặng hơn viết tay. Đo ở bước 2, chỉ chép component thật sự dùng.
- Repo có thêm một bộ dependency phải cập nhật.

## Mặc định em chọn, anh đổi được

1. UI **bật sẵn** ở cổng 10003. Trong Docker, chưa map cổng thì bên ngoài không vào được.
2. Chữ trong UI là **tiếng Anh**, theo README và repo.
3. Mỗi lần khởi động lại server phải đăng nhập lại.
