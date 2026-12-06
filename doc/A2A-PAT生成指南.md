# Next-Chats A2A 专属个人访问令牌 (PAT) 生成指南

本文档介绍如何在没有管理界面生成按钮的情况下，通过脚本手动或自动化为指定账号生成**专用于 A2A 协议交互、长有效期（默认 1 年）、且与 Web 端登录 session 严格隔离**的个人访问令牌（Bearer Token）。

---

## 一、令牌工作原理与安全特性

1. **HMAC-SHA256 标准签发**：
   Next-Chats 服务端依据 `appsettings.json` 中的 `Security.JwtKey`（取前 32 字节 UTF-8）对 JWT 签名。只要密钥与 Claims（用户 `uid`、`unique_name`、`role` 等）匹配，服务端即可合法解密与验证身份。
2. **专属客户端隔离（`client: "assistant"`）**：
   在 JWT Payload 中包含 `"client": "assistant"`，服务端会将此令牌标识为外部助手客户端：
   - 外部助手发送请求**绝不会踢掉该用户在浏览器的登录态**；
   - 用户在浏览器退出登录或刷新网页，也**绝不会导致助手的 A2A 令牌失效**。
3. **长期免刷新**：
   通过直接设定 1 年（365天）后的 `exp` 时间戳，客户端无需编写定时通过 `refreshToken` 轮换重新换取凭证的复杂逻辑，开箱即用。

---

## 二、账号与密钥参数对照

在生成令牌前，请确认目标账号的基本信息：

| 账号标识 | 字段名 | 取值参考（数据库 Users 表） |
| :--- | :--- | :--- |
| **小明 (xiaoming)** | `uid` / `sub` | `C4F9349B-8900-4B15-86B0-D5C6DB8475C6` |
| | `unique_name` | `xiaoming` |
| | `name` | `xiaoming` |
| | `role` | `["admin"]`（或 `["user"]`） |
| **管理员 (admin)** | `uid` / `sub` | `9E1553D5-7319-44C6-9E11-AF958395AB4D` |
| | `unique_name` | `admin` |
| | `name` | `Administrator` |
| | `role` | `["admin", "user"]` |
| **签名密钥 (JwtKey)** | `KEY` | `9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c5b4a39281706f5e4d3c2b1a0` |

---

## 三、生成方式（脚本模板）

### 方式 1：PowerShell 一键脚本（Windows 自带，推荐）

在 PowerShell 窗口中粘贴并运行以下脚本，即可为 `xiaoming` 签发 1 年期 A2A 令牌：

```powershell
# 1. 基础配置
$jwtKey = "9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c5b4a39281706f5e4d3c2b1a0"
$userId = "C4F9349B-8900-4B15-86B0-D5C6DB8475C6" # xiaoming 用户 ID
$username = "xiaoming"
$displayName = "xiaoming"
$roles = @("admin")
$client = "assistant"
$validDays = 365

# 2. 构造 Payload
$now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$exp = $now + ($validDays * 86400)

$headerObj = @{ alg = "HS256"; typ = "JWT" }
$payloadObj = @{
    uid         = $userId
    sub         = $userId
    unique_name = $username
    name        = $displayName
    role        = $roles
    client      = $client
    nbf         = $now - 10
    exp         = $exp
    iat         = $now
    iss         = "next-chats"
    aud         = "next-chats-web"
}

# 3. Base64Url 编码
function To-Base64Url($bytes) {
    return [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$headerJson  = $headerObj  | ConvertTo-Json -Compress
$payloadJson = $payloadObj | ConvertTo-Json -Compress

$headerB64  = To-Base64Url ([System.Text.Encoding]::UTF8.GetBytes($headerJson))
$payloadB64 = To-Base64Url ([System.Text.Encoding]::UTF8.GetBytes($payloadJson))
$dataToSign = "$headerB64.$payloadB64"

# 4. HMAC-SHA256 签名（取密钥前 32 字节 UTF-8）
$keyBytes = [System.Text.Encoding]::UTF8.GetBytes($jwtKey.Substring(0, 32))
$hmac = [System.Security.Cryptography.HMACSHA256]::new($keyBytes)
$sigBytes = $hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($dataToSign))
$sigB64 = To-Base64Url $sigBytes

$token = "$dataToSign.$sigB64"
Write-Host "`n=== xiaoming A2A 长期个人令牌 (有效期 $validDays 天) ===`n" -ForegroundColor Green
Write-Host $token
```

---

### 方式 2：Node.js 跨平台脚本

创建 `generate-a2a-token.mjs`，执行 `node generate-a2a-token.mjs`：

```javascript
import { createHmac } from 'node:crypto';

// 1. 核心参数
const KEY = '9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c5b4a39281706f5e4d3c2b1a0';
const UID = 'C4F9349B-8900-4B15-86B0-D5C6DB8475C6'; // xiaoming 的 ID
const USERNAME = 'xiaoming';
const NAME = 'xiaoming';
const ROLES = ['admin'];
const CLIENT = 'assistant';
const VALID_DAYS = 365;

// 2. Base64Url 辅助函数
const b64u = (o) => Buffer.from(JSON.stringify(o)).toString('base64url');

const now = Math.floor(Date.now() / 1000);
const exp = now + VALID_DAYS * 86400;

const header = b64u({ alg: 'HS256', typ: 'JWT' });
const payload = b64u({
  uid: UID,
  sub: UID,
  unique_name: USERNAME,
  name: NAME,
  role: ROLES,
  client: CLIENT,
  nbf: now - 10,
  exp: exp,
  iat: now,
  iss: 'next-chats',
  aud: 'next-chats-web',
});

// 3. 计算 HMAC-SHA256
const keyBytes = Buffer.from(KEY.slice(0, 32), 'utf8');
const sig = createHmac('sha256', keyBytes).update(`${header}.${payload}`).digest('base64url');

const token = `${header}.${payload}.${sig}`;
console.log('=== 生成的 A2A 长期个人令牌 ===');
console.log(token);
```

---

## 四、已生成的可用凭据（现成可用）

以下是已为账号 `xiaoming` 生成、并在生产环境 6500（`http://localhost:6500/a2a`）完成全链路真实验签的长期令牌：

- **所属用户**：`xiaoming`（用户 ID：`C4F9349B-8900-4B15-86B0-D5C6DB8475C6`）
- **客户端标识**：`client: "assistant"`
- **有效期**：1 年（生效期至 **2027 年 12 月**）
- **Bearer 令牌明文**：
  ```text
  eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ1aWQiOiJDNEY5MzQ5Qi04OTAwLTRCMTUtODZCMC1ENUM2REI4NDc1QzYiLCJzdWIiOiJDNEY5MzQ5Qi04OTAwLTRCMTUtODZCMC1ENUM2REI4NDc1QzYiLCJ1bmlxdWVfbmFtZSI6InhpYW9taW5nIiwibmFtZSI6InhpYW9taW5nIiwicm9sZSI6WyJhZG1pbiJdLCJjbGllbnQiOiJhc3Npc3RhbnQiLCJuYmYiOjE3OTY1NTAzNTksImV4cCI6MTgyODA4NjM2OSwiaWF0IjoxNzk2NTUwMzY5LCJpc3MiOiJuZXh0LWNoYXRzIiwiYXVkIjoibmV4dC1jaGF0cy13ZWIifQ.SSMMPJfeIAlHEUkgnGWxMqPDoFy-nXItDAWyiCmFuhs
  ```

---

## 五、在 super-assistent 中的配置示范

在客户端请求 Next-Chats 的 A2A 接口时，HTTP 请求头设置如下：

```http
POST /a2a HTTP/1.1
Host: localhost:6500
Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ1aWQiOiJDNEY5MzQ5Qi04OTAwLTRCMTUtODZCMC1ENUM2REI4NDc1QzYiLCJzdWIiOiJDNEY5MzQ5Qi04OTAwLTRCMTUtODZCMC1ENUM2REI4NDc1QzYiLCJ1bmlxdWVfbmFtZSI6InhpYW9taW5nIiwibmFtZSI6InhpYW9taW5nIiwicm9sZSI6WyJhZG1pbiJdLCJjbGllbnQiOiJhc3Npc3RhbnQiLCJuYmYiOjE3OTY1NTAzNTksImV4cCI6MTgyODA4NjM2OSwiaWF0IjoxNzk2NTUwMzY5LCJpc3MiOiJuZXh0LWNoYXRzIiwiYXVkIjoibmV4dC1jaGF0cy13ZWIifQ.SSMMPJfeIAlHEUkgnGWxMqPDoFy-nXItDAWyiCmFuhs
A2A-Version: 1.0
Content-Type: application/json

{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "GetTask",
  "params": {
    "id": "00000000-0000-0000-0000-000000000000"
  }
}
```
