# 正式部署验收及发布日志校验

在 Kitopia 仓库根目录使用 PowerShell 7、.NET 10 SDK 和支持原生 ML-DSA 的系统（Linux 需要 OpenSSL 3.5+）。准备从可信渠道取得的发布根证书公开 DER 文件，核对输出的 SHA256 指纹。无需提供私钥、口令、令牌或管理员权限。

正式环境默认使用 `https://api.kitopia.top:5111` 和 `https://update.kitopia.top`。

```powershell
pwsh -NoProfile -File ./tools/VerifyDeployment/VerifyDeployment.ps1 `
  -RootCertificate 'D:\Kitopia\public\root.der'
```

本地验收时同时覆盖两个地址。如果同一个 WebAPI 提供两套路由，可将两者设为相同地址。只接受 HTTPS 源地址（可含端口），TLS 证书须已受系统信任并匹配主机名。未覆盖的地址仍指向正式环境。

```powershell
pwsh -NoProfile -File ./tools/VerifyDeployment/VerifyDeployment.ps1 `
  -RootCertificate 'D:\Kitopia\local\root.der' `
  -ApiBaseUrl https://localhost:5111 `
  -LegacyBaseUrl https://localhost:5111
if ($LASTEXITCODE -ne 0) { throw '部署验收失败' }
```

脚本用 `dotnet run` 构建并运行当前工具，首次构建需要还原 `NuGet.Versioning`。仅向目标发起 GET 和 HEAD，不跟随重定向，不保存或执行安装包，不调用发布、同步或管理接口。验收总时限 1 小时。全部通过时打印 `PASS`，退出码为 0。HTTP 错误、空响应、验签、内容或兼容性检查失败均以非零退出码结束。建议在版本切换完成后运行，避免跨版本读数。

- 从 `/api/v1/download/trust` 读取在线策略。直接编译客户端 `ArtifactProtocol.cs`，用本地根证书验证策略、证书链、用途、有效期、撤销、最低序号及清单签名。单次运行不保存历史策略版本。
- 请求 `client/latest?rid=…&allowPrerelease=false` 的 `win-x64` 和 `win-arm64`。检查产品、发布状态、安装包类型、RID、稳定版本、文件名、同版本和不同制品 ID。
- 通过 `/api/v1/download/log/head` 验证独立 `log` 用途的 ML-DSA 签名树头，拒绝超过 15 分钟的树头。用两份原始清单载荷分别重算包含证明，要求与同一个签名树根一致。保留验收输出中的树大小和根哈希，另行归档签名树头。单次验收不持久化历史树头，也不自动核对跨次一致性。
- 核对旧版 `/repos/Maklith/kitopia/releases` 中第一条非草稿稳定版及三项资产的名称、大小和 HTTPS 路径。接受旧域名或指定旧版源地址生成的精确链接，始终用 `-LegacyBaseUrl` 和预期路径构造请求。`Kitopia{版本}_Installer.exe` 必须与 x64 清单一致。
- 对新版 `/api/v1/download/content/{id}` 和 `/api/v1/download/client/installer/{rid}` 分别验证 HEAD。两类新版入口和三个仅支持 GET 的旧版下载地址均检查 ETag、长度、Range/If-Range 的 206 和 Content-Range、前缀字节与完整下载的流式 SHA256。总计完整读取七次安装包，约为四份 x64 和三份 arm64，另有少量范围请求。

## 离线回归

```powershell
dotnet run --project ./tools/VerifyDeployment/OfflineChecks/OfflineChecks.csproj -c Release
```

测试程序在内存中生成临时 ML-DSA 证书、策略、签名清单和模拟 HTTP 响应，不连接部署环境。它不覆盖真实 TLS、代理和服务端行为。
