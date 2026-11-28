# Hướng Dẫn Chi Tiết: Kiểm Tra Quota & Usage Của Google Antigravity Qua Cloud Code OAuth API

Tài liệu này mô tả chi tiết quy trình từng bước (step-by-step) để kiểm tra **Usage / Quota** của thuê bao (subscription) Google Antigravity bằng cách gọi trực tiếp **Google Cloud Code API (`cloudcode-pa.googleapis.com`)** từ xa thông qua **Google OAuth Access / Refresh Token**.

---

## Mục Lục
1. [Kiến Trúc Xác Thực & Vị Trí Lưu Trữ Credentials Trên Máy (Local Locations)](#1-kiến-trúc-xác-thực--vị-trí-lưu-trữ-credentials-trên-máy-local-locations)
2. [Các Thành Phần Của OAuth Credentials](#2-các-thành-phần-của-oauth-credentials)
3. [Quy Trình Step-by-Step: Lấy Access Token & Gọi API Kiểm Tra Quota](#3-quy-trình-step-by-step-lấy-access-token--gọi-api-kiểm-tra-quota)
4. [Tài Liệu Chính Thức (Official Documentation) & Chính Sách API](#4-tài-liệu-chính-thức-official-documentation--chính-sách-api)
5. [Các Lưu Ý Quan Trọng Về Rate Limit, Race Condition & Thiết Kế Automation](#5-các-lưu-ý-quan-trọng-về-rate-limit-race-condition--thiết-kế-automation)

---

## 1. Kiến Trúc Xác Thực & Vị Trí Lưu Trữ Credentials Trên Máy (Local Locations)

Khi bạn đăng nhập vào **Google Antigravity** (qua Antigravity IDE, Antigravity 2.0 Desktop App, hoặc `agy` CLI), hệ thống thực hiện luồng xác thực **Google OAuth 2.0** và lưu trữ thông tin phiên đăng nhập (bao gồm `accessToken` ngắn hạn và `refreshToken` dài hạn) trên ổ cứng cục bộ.

Tùy thuộc vào công cụ Antigravity bạn đang sử dụng, thông tin xác thực được lưu ở các vị trí sau:

### A. Trên Antigravity IDE / Antigravity 2.0 Desktop App (`state.vscdb`)
Antigravity IDE (dựa trên nền tảng VS Code) lưu trữ trạng thái đồng bộ OAuth trong cơ sở dữ liệu SQLite (`ItemTable`) của `globalStorage`:

| Hệ Điều Hành | Đường Dẫn Lưu Trữ (`state.vscdb`) |
| :--- | :--- |
| **Windows** | `%APPDATA%\Antigravity\User\globalStorage\state.vscdb`<br>*(hoặc `%APPDATA%\Antigravity IDE\User\globalStorage\state.vscdb`)* |
| **macOS** | `~/Library/Application Support/Antigravity/User/globalStorage/state.vscdb`<br>*(hoặc `~/Library/Application Support/Antigravity IDE/User/globalStorage/state.vscdb`)* |
| **Linux** | `~/.config/Antigravity/User/globalStorage/state.vscdb`<br>*(hoặc `~/.config/Antigravity IDE/User/globalStorage/state.vscdb`)* |

* **Database Table**: `ItemTable`
* **Key lưu trữ**: `antigravityUnifiedStateSync.oauthToken` (quản lý bởi topic `uss-oauth` và `oauthTokenInfoSentinelKey`).

### B. Trên Antigravity CLI (`agy`)
Khi bạn đăng nhập qua `agy` CLI trong terminal, thông tin cấu hình và token của CLI được lưu tại thư mục cấu hình `.gemini`:

| Hệ Điều Hành | Đường Dẫn Lưu Trữ |
| :--- | :--- |
| **Windows** | `%USERPROFILE%\.gemini\antigravity-cli\` *(hoặc `%USERPROFILE%\.gemini\antigravity\`)* |
| **macOS / Linux** | `~/.gemini/antigravity-cli/antigravity-oauth-token` *(cùng với `settings.json`)* |

### C. Trên Các Công Cụ Quản Lý Đa Tài Khoản / Wrapper Plugins
Nếu bạn sử dụng các công cụ quản lý nhiều tài khoản hoặc plugin bên thứ ba (như `antigravity-usage`, `opencode`, `codexbar`), file credentials thường được trích xuất và lưu dưới dạng JSON thuần tại:
* `~/.config/opencode/antigravity-accounts.json`
* `~/.codexbar/antigravity/oauth_creds.json`

---

## 2. Các Thành Phần Của OAuth Credentials

Một bộ OAuth Credentials đầy đủ của Antigravity (khi giải mã từ `antigravityUnifiedStateSync.oauthToken` hoặc file JSON của CLI) bao gồm **2 nhóm thành phần chính**:

### Nhóm 1: Token Instance Fields (`oauthTokenInfoSentinelKey`)
Đây là các trường gắn liền với phiên đăng nhập của tài khoản Google cá nhân của bạn:

| Tên Trường | Kiểu Dữ Liệu | Định Dạng / Ví Dụ | Mô Tả Chi Tiết |
| :--- | :--- | :--- | :--- |
| **`accessToken`** (`access_token`) | `String` | `ya29.a0AXooC...` | **Short-lived Bearer Token** (thường có hiệu lực trong **3600 giây / 1 giờ**). Dùng trực tiếp trong header `Authorization: Bearer <accessToken>` khi gọi API kiểm tra quota. |
| **`refreshToken`** (`refresh_token`) | `String` | `1//0g...` | **Long-lived Token**. Không hết hạn trừ khi user thu hồi quyền (revoke) hoặc đổi mật khẩu. Dùng để xin cấp lại `accessToken` mới thông qua `oauth2.googleapis.com/token`. |
| **`expiry`** (`expiry_date`) | `Number` / `String` | `1764345600000` hoặc ISO-8601 | Thời điểm hết hạn của `accessToken` hiện tại (Unix epoch milliseconds hoặc RFC 3339 timestamp). |
| **`tokenType`** (`token_type`) | `String` | `"Bearer"` | Loại token xác thực HTTP (luôn là `"Bearer"`). |
| **`scope`** | `String` | `https://www.googleapis.com/auth/cloud-platform ...` | Danh sách các quyền (OAuth scopes) đã được cấp cho ứng dụng Antigravity / Cloud Code. |
| **`isGcpTos`** | `Boolean` | `true` / `false` | Cờ xác nhận tài khoản đã chấp thuận điều khoản dịch vụ của Google Cloud hay chưa. |

### Nhóm 2: OAuth Client Metadata (Dùng khi Refresh Token)
Để đổi từ `refreshToken` sang `accessToken` mới mà không cần mở trình duyệt, request OAuth cần thêm định danh của OAuth Client (được đóng gói sẵn trong ứng dụng Antigravity / Cloud Code):
* **`client_id`**: Định danh OAuth 2.0 Client của Google Cloud Code / Antigravity (`*.apps.googleusercontent.com`).
* **`client_secret`**: Chuỗi khóa bí mật đi kèm với OAuth Desktop Client (`GOCSPX-...`).
* **`grant_type`**: Luôn đặt là `"refresh_token"`.

---

## 3. Quy Trình Step-by-Step: Lấy Access Token & Gọi API Kiểm Tra Quota

Dưới đây là quy trình chuẩn gồm **4 bước** để tự động hóa việc lấy token và truy vấn quota từ xa.

```mermaid
sequenceDiagram
    participant Script as Automation Script
    participant LocalDB as Local Storage (state.vscdb / JSON)
    participant GoogleOAuth as oauth2.googleapis.com
    participant CloudCode as cloudcode-pa.googleapis.com

    Script->>LocalDB: Bước 1: Đọc refreshToken & accessToken (cùng expiry)
    alt accessToken đã hết hạn (hoặc sắp hết hạn < 5 phút)
        Script->>GoogleOAuth: Bước 2: POST /token (grant_type=refresh_token)
        GoogleOAuth-->>Script: Trả về access_token mới (ya29...) & expires_in (3600s)
        Script->>LocalDB: Cập nhật cache access_token mới
    end
    Script->>CloudCode: Bước 3: POST /v1internal:fetchAvailableModels (Bearer access_token)
    CloudCode-->>Script: Bước 4: Trả về JSON models + quotaInfo (remainingFraction, resetTime)
```

---

### Bước 1: Trích xuất `accessToken` / `refreshToken` từ máy Local
Nếu Antigravity IDE đang được đăng nhập trên máy, bạn có thể đọc trực tiếp từ SQLite database `state.vscdb`:

```python
import sqlite3
import os
import json

# Đường dẫn mặc định trên Windows
db_path = os.path.expandvars(r"%APPDATA%\Antigravity\User\globalStorage\state.vscdb")

conn = sqlite3.connect(db_path)
cursor = conn.cursor()
cursor.execute(
    "SELECT value FROM ItemTable WHERE key = 'antigravityUnifiedStateSync.oauthToken'"
)
row = cursor.fetchone()
conn.close()

if row:
    raw_value = row[0]
    print("Raw OAuth State:", raw_value)
```
*(Lưu ý: Trong một số phiên bản Antigravity, giá trị trong `state.vscdb` được bọc dưới dạng chuỗi Base64/Protobuf sentinel. Bạn có thể trích xuất chuỗi bắt đầu bằng `ya29.` cho `accessToken` và `1//` cho `refreshToken`).*

---

### Bước 2: Đổi `refresh_token` lấy `access_token` mới (OAuth Token Exchange)
Khi `accessToken` hết hạn (sau 1 giờ), gọi chuẩn Google OAuth 2.0 endpoint để lấy `access_token` mới:

* **Endpoint**: `POST https://oauth2.googleapis.com/token`
* **Content-Type**: `application/x-www-form-urlencoded` (hoặc `application/json`)

**Ví dụ gọi bằng `curl`:**
```bash
curl -sS -X POST "https://oauth2.googleapis.com/token" \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "client_id=<ANTIGRAVITY_OAUTH_CLIENT_ID>" \
  -d "client_secret=<ANTIGRAVITY_OAUTH_CLIENT_SECRET>" \
  -d "refresh_token=<YOUR_REFRESH_TOKEN_1//...>" \
  -d "grant_type=refresh_token"
```

**Kết quả trả về:**
```json
{
  "access_token": "ya29.a0AXooC...",
  "expires_in": 3599,
  "scope": "https://www.googleapis.com/auth/cloud-platform ...",
  "token_type": "Bearer"
}
```

---

### Bước 3: Gọi Cloud Code API để lấy thông tin Quota của Subscription
Sau khi có `access_token` hợp lệ, bạn gọi trực tiếp vào hệ thống backend của Antigravity (`cloudcode-pa.googleapis.com`).

#### Endpoint 3.1: Lấy hạn mức chi tiết theo từng Model (`fetchAvailableModels`) — **Khuyên dùng**
Endpoint này ổn định nhất và trả về chính xác tỷ lệ phần trăm quota còn lại (`remainingFraction`) cùng thời điểm reset (`resetTime`) của từng model trong gói cước (Gemini Pro/Flash, Claude Sonnet/Opus, GPT,...).

* **URL**: `POST https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels`
* **Headers bắt buộc**:
  * `Authorization: Bearer <YOUR_ACCESS_TOKEN>`
  * `Content-Type: application/json`
  * `User-Agent: antigravity/hub/2.24.0` *(Rất quan trọng: cần truyền đúng định dạng User-Agent của Antigravity version mới để backend trả về đầy đủ tất cả các nhóm model bucket).*
* **Payload**:
  * `{"project": "aicode-consumers"}` *(Project mặc định cho tài khoản cá nhân / consumer subscription; hoặc truyền GCP project ID nếu dùng bản Enterprise).*

**Ví dụ gọi bằng `curl`:**
```bash
curl -sS -X POST "https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels" \
  -H "Authorization: Bearer ya29.a0AXooC..." \
  -H "Content-Type: application/json" \
  -H "User-Agent: antigravity/hub/2.24.0" \
  -d '{"project": "aicode-consumers"}'
```

#### Endpoint 3.2: Lấy tổng hợp Quota người dùng (`retrieveUserQuotaSummary`)
* **URL**: `POST https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary` (hoặc `https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary`)
* **Payload**: `{"project": "aicode-consumers"}`
* *Lưu ý*: Với một số gói tài khoản cá nhân (Free/Pro), endpoint `retrieveUserQuotaSummary` khi gọi trực tiếp từ xa có thể trả về `HTTP 403 PERMISSION_DENIED`. Do đó, **`fetchAvailableModels` luôn là endpoint chính xác và đáng tin cậy nhất** để kiểm tra quota từ xa.

---

### Bước 4: Đọc & Phân Tích Dữ Liệu JSON Trả Về (Response Parsing)

Kết quả trả về từ `fetchAvailableModels` có cấu trúc như sau:

```json
{
  "models": {
    "gemini-2.5-pro": {
      "displayName": "Gemini 2.5 Pro",
      "quotaInfo": {
        "remainingFraction": 0.85,
        "resetTime": "2026-11-29T03:00:00Z"
      }
    },
    "claude-3-7-sonnet": {
      "displayName": "Claude 3.7 Sonnet",
      "quotaInfo": {
        "resetTime": "2026-11-29T01:30:00Z",
        "isExhausted": true
      }
    }
  }
}
```

> [!IMPORTANT]
> **Quy tắc Proto3 Serialization cực kỳ quan trọng khi parse `remainingFraction`:**
> Backend của Google sử dụng **Protobuf v3 (proto3)** để serialize sang JSON. Trong proto3, nếu một trường kiểu số thực (`float`/`double`) có giá trị bằng **`0.0`** (giá trị mặc định), trường đó **sẽ bị lược bỏ hoàn toàn khỏi JSON trả về**.
> - Nếu `quotaInfo` có `resetTime` nhưng **không có** trường `remainingFraction` (hoặc `isExhausted: true`), điều đó có nghĩa là **Quota đã hết sạch (`0%` còn lại)** chứ không phải là không giới hạn!
> - Khi code parser trong script automation: `remaining = quota_info.get("remainingFraction", 0.0)`.

---

## 4. Tài Liệu Chính Thức (Official Documentation) & Chính Sách API

Dưới đây là danh sách các tài liệu chính thức của Google Antigravity liên quan đến việc kiểm tra Quota, Usage và cơ chế hoạt động của CLI / App:

1. **Antigravity CLI Reference — `/usage` & `/quota` Command**:
   * **URL**: https://antigravity.google/docs/cli/reference (bản Markdown cho LLM/Agent: https://antigravity.google/docs/cli/reference.md)
   * **Nội dung**: Tài liệu chính thức mô tả lệnh `/usage` (và alias `/quota`) trong Antigravity CLI. Khi người dùng gõ `/usage`, CLI sẽ chủ động gọi lên backend để làm mới trạng thái cấu hình và mở bảng **Models & Quota TUI panel** hiển thị hạn mức còn lại của từng nhóm model (cửa sổ 5 giờ và hạn mức tuần).
2. **Antigravity Features & Model Groups**:
   * **URL**: https://antigravity.google/docs/features (bản Markdown: https://antigravity.google/docs/features.md)
   * **Nội dung**: Giải thích cách các model chia sẻ chung hạn mức (model pools/groups) và các tính năng của Antigravity IDE, App 2.0 và CLI.
3. **Antigravity Changelog & Release Notes**:
   * **URL**: https://antigravity.google/docs/changelog (bản Markdown: https://antigravity.google/docs/changelog.md)
   * **Nội dung**: Ghi nhận lịch sử cập nhật của bảng `/usage`, cơ chế kiểm tra quota theo thời gian thực trên CLI và phần hiển thị Models & Quota trong Settings của ứng dụng.
4. **Antigravity Documentation Index (Sitemap)**:
   * **URL**: https://antigravity.google/llms.txt
   * **Nội dung**: Danh mục toàn bộ các trang tài liệu chính thức của Google Antigravity.

> [!WARNING]
> **Lưu ý về tính chất "Internal API" vs "Public REST API":**
> Trong tài liệu chính thức của Google Antigravity, Google chỉ công bố thao tác kiểm tra qua giao diện chính thức (lệnh `/usage` trên CLI và tab **Settings > Models** trên App/IDE).
> Các endpoint `cloudcode-pa.googleapis.com/v1internal:*` là **Internal Partner/Client Endpoints** mà chính binary của Antigravity CLI và IDE gọi ở tầng dưới khi bạn bấm xem Quota. Google **không** cung cấp SLA public cho các script bên thứ ba gọi trực tiếp vào `/v1internal:*`, và việc tái sử dụng OAuth token của Antigravity cho các công cụ proxy bên ngoài có thể bị giới hạn bởi chính sách điều khoản dịch vụ (ToS).

---

## 5. Các Lưu Ý Quan Trọng Về Rate Limit, Race Condition & Thiết Kế Automation

Vì bạn muốn áp dụng cơ chế kiểm tra usage này vào **Automation**, bạn bắt buộc phải xử lý các vấn đề về **Rate Limit** và **OAuth Token Race Condition** dưới đây để tránh làm gián đoạn phiên làm việc của Agent hoặc bị khóa tài khoản tạm thời:

### 5.1. OAuth Refresh Token Race Condition & Token Churn
* **Tái sử dụng `access_token` (Caching)**:
  * Mỗi `access_token` có thời hạn **1 giờ (3600 giây)**.
  * **Tuyệt đối không** gọi `https://oauth2.googleapis.com/token` để xin `access_token` mới ở mỗi lần check quota! Nếu script automation của bạn gọi refresh token liên tục mỗi phút, hệ thống OAuth của Google sẽ đánh dấu hành vi bất thường (token churn) và trả về lỗi `429 Too Many Requests` hoặc vô hiệu hóa (revoke) luôn `refresh_token`.
  * **Giải pháp**: Lưu `access_token` và `expiry` vào file cache/memory. Chỉ gọi refresh khi `current_time >= expiry - 300` (trước khi hết hạn 5 phút).
* **Xung đột (Race Condition) giữa Automation Script và Antigravity App**:
  * Nếu bạn đọc trực tiếp `accessToken` từ `state.vscdb` trong lúc Antigravity IDE đang mở, file SQLite có thể đang bị lock (WAL mode).
  * **Giải pháp**: Khi kết nối SQLite `state.vscdb` từ script automation, luôn mở ở chế độ **Read-Only** (`sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)`) hoặc copy file ra thư mục tạm trước khi đọc để tránh gây lỗi `SQLITE_BUSY` cho IDE.

### 5.2. Rate Limit Của Endpoint `cloudcode-pa.googleapis.com`
* **Tần suất Polling hợp lý (Polling Interval)**:
  * Quota của Antigravity hoạt động theo chu kỳ **5 giờ (rolling 5-hour window)** và **1 tuần (weekly baseline)**.
  * Việc gọi `fetchAvailableModels` liên tục mỗi vài giây là không cần thiết và sẽ tiêu tốn rate limit của control plane (`cloudcode-pa.googleapis.com`).
  * **Khuyến nghị cho Automation**:
    * **Idle / Background Monitoring**: Chỉ gọi kiểm tra mỗi **5 – 15 phút/lần** ( kèm thêm random jitter ±30 giây để tránh đồng bộ hóa request nếu chạy nhiều worker).
    * **Pre-flight Check (Trước khi chạy Batch / Workflow lớn)**: Gọi 1 lần duy nhất trước khi kích hoạt một tác vụ Agent nặng để quyết định xem nên chọn model nào (ví dụ: nếu `gemini-pro` còn `< 10%`, tự động fallback sang `gemini-flash`).
* **Xử lý lỗi `HTTP 429 (RESOURCE_EXHAUSTED)` & Exponential Backoff**:
  * Nếu nhận được mã lỗi `HTTP 429` hoặc `HTTP 503` từ `cloudcode-pa.googleapis.com`:
    ```json
    {
      "error": {
        "code": 429,
        "status": "RESOURCE_EXHAUSTED",
        "details": [{ "reason": "RATE_LIMIT_EXCEEDED", "domain": "cloudcode-pa.googleapis.com" }]
      }
    }
    ```
  * Script automation **phải dừng polling ngay lập tức** và áp dụng **Exponential Backoff** (ví dụ: đợi `60s -> 120s -> 300s`), hoặc ngủ (sleep) cho đến thời điểm `resetTime` gần nhất đã ghi nhận được trước đó. Việc spam request liên tục khi đang bị 429 có thể dẫn đến soft-lockout kéo dài cho tài khoản.

### 5.3. Đồng bộ Header `User-Agent`
* Backend `cloudcode-pa.googleapis.com` lọc danh sách model trả về dựa trên phiên bản client trong header `User-Agent`.
* Nếu truyền `User-Agent` mặc định của thư viện (như `python-requests/2.31.0` hoặc `curl/8.0`) hoặc phiên bản quá cũ (`antigravity/hub/1.0.0`), API có thể trả về danh sách rỗng hoặc báo `100%` ảo cho các model mới.
* Luôn cấu hình biến hằng số `USER_AGENT = "antigravity/hub/2.24.0"` (hoặc cập nhật theo phiên bản Antigravity mới nhất trên máy của bạn).
