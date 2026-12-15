# 离线签发与策略续签

在可信构建机的仓库根目录执行 `dotnet build tools/ReleaseCertificates/ReleaseCertificates.csproj -c Release`。将 `tools/ReleaseCertificates/bin/Release/net10.0/` 整个目录复制到离线机，例如 `D:\KitopiaTool`。脚本从自身所在目录加载工具，无需仓库、SDK、联网还原或发布流程。离线机需有 PowerShell 7、`dotnet` 可用的 .NET 10 运行时和原生 ML-DSA 支持。先核对系统时间和工具来源。

## 首次初始化

选择仓库和同步盘以外的本地加密磁盘。预先限制父目录 ACL 仅授权操作员可访问，Windows 输出继承该 ACL。下例的 `E:\Offline` 是受控父目录，目标 `Kitopia` 必须不存在。

```powershell
pwsh -NoProfile -File D:\KitopiaTool\ReleaseCertificates.ps1 -Initialize -Directory E:\Offline\Kitopia
```

按提示分别输入、确认五个互不相同的强口令，每个至少 16 个字符，单行。脚本使用遮蔽输入和子进程标准输入管道。请通过可信的离线密码管理器保管口令，避免将其写入命令行、脚本、日志或输出目录。程序仅输出公开指纹和策略信息。所有材料先写入同级临时目录，完成后整体移入新目录。已存在的目标目录（包括空目录）会被拒绝。

| 文件前缀 | 密钥与用途 | 有效期上限 |
| --- | --- | --- |
| `root` | ML-DSA-87 根 CA，签发叶证书和策略 | 15 年 |
| `client` | ML-DSA-65 客户端签名 | 2 年 |
| `plugin` | ML-DSA-65 插件签名 | 1 年 |
| `scenario` | ML-DSA-65 情景签名 | 1 年 |
| `log` | ML-DSA-65 日志签名，独立 EKU 和密钥 | 1 年 |

每组包含 `.der` 公开证书和 `.p8` 加密 PKCS#8 私钥。初始 `policy.signed.json` 版本为 1，撤销列表为空，`minimumClientSequence` 为 0。记录 `root.der` 的 SHA-256 指纹和当前策略版本，另存可信离线备份。仅分发公开根、签名策略及各签名方自身的叶证书与加密私钥，口令分渠道交付。`root.p8` 始终离线。

## 续签与恢复

续签只需同一目录中的 `root.der`、`root.p8`、`policy.signed.json` 以及提示输入的根口令。操作前将根指纹与最近已部署的策略版本同独立可信记录核对，防止整套材料被替换或旧的合法策略被回滚。先备份当前策略，避免其他工具同时编辑此目录。

```powershell
pwsh -NoProfile -File D:\KitopiaTool\ReleaseCertificates.ps1 -Renew -Directory E:\Offline\Kitopia -ValidDays 365
```

`-ValidDays` 同时适用于初始化和续签，范围 1–366 天，默认 365 天，从当前 UTC 时间计算。普通续签通过共享 `ArtifactProtocol.VerifyPolicy` 验证旧策略，保留两个撤销列表及客户端序号下限，将版本加一并刷新签发时间与到期时间。新签名需通过常规验证，写入同级 `policy.signed.json.tmp` 并刷盘后再原子替换。已有临时文件会阻止续签。异常断电后先确认无并发操作、核对原件及备份，再隔离遗留临时文件。使用支持原子替换的本地文件系统。

仅当策略已经过期且根仍有效时运行恢复命令。

```powershell
pwsh -NoProfile -File D:\KitopiaTool\ReleaseCertificates.ps1 -Renew -RecoverExpired -Directory E:\Offline\Kitopia
```

恢复通过共享 `VerifyPolicyForRenewal` 验证原件，仅放宽策略到期时间。根不匹配、签名无效、字段非法、口令错误或版本溢出均中止。将新的 `policy.signed.json` 分发至使用方并更新独立版本记录。续签不会轮换叶证书或自动发布。

## 单独签发与测试

底层命令仍支持 `root <prefix>`、`issue <rootPrefix> <client|plugin|scenario|log> <prefix>` 和 `policy <rootPrefix> <policy.json> <output.json>`。例如，在受控离线进程中通过密码管理器提供 `KITOPIA_ROOT_PASSWORD` 和独立的 `KITOPIA_SIGNER_PASSWORD` 后，运行 `dotnet D:\KitopiaTool\ReleaseCertificates.dll issue E:\Offline\Kitopia\root log E:\Offline\Kitopia\log-next`，使用新前缀并在完成后清除进程口令。单独签发时由操作员确保新口令与其他用途均不同。叶证书有效期不会超过根。底层 `policy` 用于签署另行审核的策略变更，续签请使用上述脚本。

构建后在仓库根目录运行 `pwsh -NoProfile -File tools/ReleaseCertificates/Test-ReleaseCertificates.ps1`。测试需要 PowerShell 7.6（直接加载 .NET 10 程序集）和原生 ML-DSA。测试生成随机口令、模拟遮蔽输入，在系统临时目录签发并在 `finally` 清理，不读取正式证书或触发发布。
