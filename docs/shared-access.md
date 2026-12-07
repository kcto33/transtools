# 朋友共享服务

共享服务用于少量朋友/同事共用软件，由提供者承担千问调用费用。朋友只需输入一次邀请码，不需要设置服务商 API Key。

## 已部署的服务

- Azure：`washpayer-hk-vm`，`WASHPAYER-RG`，East Asia（香港）。复用现有主机，没有创建新的付费云资源。
- HTTPS：`https://transtools-kcto33.eastasia.cloudapp.azure.com`。
- 健康检查：`GET /healthz`，只返回服务状态。
- 授权进程：`transtools-auth.service`，仅监听 `127.0.0.1:8791`。
- HTTPS：Caddy，使用单独的 `/etc/caddy/transtools-auth.Caddyfile` 和 systemd drop-in。
- 程序：`/opt/transtools-auth/current` → `releases/20261207-initial`。
- 配置：`/etc/transtools-auth/config.json`，`0640 root:transtools-auth`，包含服务商永久密钥。
- 激活数据库：`/var/lib/transtools-auth/access.sqlite3`，目录仅授权服务用户可访问。
- Python 依赖：独立 venv `/opt/transtools-auth/venv`。

现有 `washpayer-relay` 和 `cloudflared` 继续使用原配置。

## 使用方式

1. 打开支持共享服务的应用版本，进入「设置 → 翻译 API → 激活或管理共享服务」。
2. 输入邀请码并激活。默认服务地址已经配置，无需修改高级选项。
3. 翻译和万物查询均可直接使用。激活窗口会预取千问凭证，应用启动后也会在后台预取和续期。
4. 「使用自己的配置」会停用共享模式，恢复使用原来的翻译平台和千问设置；原有 Key、模型、快捷键等不会被覆盖。再次打开激活窗口，邀请码留空即可恢复已有激活。

一个邀请码用于一次设备激活，默认 7 天内有效。应用重启、覆盖升级会保留激活；删除设置文件、换电脑或换 Windows 用户需要重新激活。激活身份由应用生成并保存，不是不可复制的硬件授权。

## 请求路径和延迟

```mermaid
sequenceDiagram
  participant App as 客户端
  participant Auth as 香港授权服务
  participant Qwen as 千问
  App->>Auth: 首次激活：邀请码 + 设备身份
  Auth-->>App: 激活确认、有道配置、模型预设
  App->>Auth: 启动预取 / 后台续期
  Auth->>Qwen: 永久 Key 签发短期凭证
  Qwen-->>Auth: st-*，有效期 300 秒
  Auth-->>App: 短期凭证
  App->>Qwen: 查询、截图、语音直接调用
  Qwen-->>App: 流式结果
```

- 有道 AppId/AppSecret 在激活后下发，用 Windows DPAPI 保存，日常翻译直接请求有道。
- 千问永久 Key 只存放在 VPS。客户端的 `st-*` 临时凭证仅在内存中缓存，不写入设置文件。
- 后台每 30 秒检查凭证，剩余约 90 秒时续期，并合并并发刷新。
- 正常查询使用有效缓存，不需要先请求 VPS。首次使用、刚重启且预取未完成、或凭证已过期时，仍可能等待一次凭证请求。
- 后台刷新失败时，尚有效的凭证仍可用于查询；过期后会提示重试，不会切换到个人永久 Key。
- 服务不接收查询正文、截图或语音，不代理模型流量。

## 管理邀请码和设备

管理员使用现有 SSH 密钥登录；管理接口不公开到互联网。

生成一个邀请码（将 `friend-name` 替换成便于识别的名字）：

```powershell
ssh azureuser@20.239.185.92 "cd /opt/transtools-auth/current && sudo -n -u transtools-auth /opt/transtools-auth/venv/bin/python -m auth_service.admin invite --label friend-name"
```

列出激活设备：

```powershell
ssh azureuser@20.239.185.92 "cd /opt/transtools-auth/current && sudo -n -u transtools-auth /opt/transtools-auth/venv/bin/python -m auth_service.admin devices"
```

禁用某设备的后续签发（替换 `DEVICE_UUID`）：

```powershell
ssh azureuser@20.239.185.92 "cd /opt/transtools-auth/current && sudo -n -u transtools-auth /opt/transtools-auth/venv/bin/python -m auth_service.admin disable DEVICE_UUID"
```

将 `disable` 改为 `enable` 可恢复。数据库只保留邀请码和设备凭据的哈希，不保存其明文；邀请码仅在生成时展示，请妥善转交。

## 凭证边界

千问临时凭证继承父 Key 的全部权限，已经签发的凭证不能提前撤销，最长等本服务设置的 5 分钟后过期。服务可以控制激活与续期，无法在客户端直连模式下准确统计或限制每人的实际调用量。模型范围和预算需要在服务商侧设置，正式长期共享宜使用独立、限定模型权限的父 Key。

有道采用用户同意的直接下发方式。DPAPI 用于保护本机保存的数据，使用客户端的人仍可提取自己收到的有道 Key；禁用激活不会让已经缓存的有道 Key 失效，撤销需在有道侧更换密钥。

临时凭证的地域应与千问 API 匹配。本部署沿用原来的北京地域 API，香港是授权服务器所在地，无需迁移现有模型配置。参考：[阿里云临时 API Key 文档](https://help.aliyun.com/zh/model-studio/generate-temporary-api-key)。

## 开发与验证

```powershell
python -m pytest server/tests
dotnet test .\ScreenTranslator.Tests\ScreenTranslator.Tests.csproj -c Release -warnaserror
```

服务端测试从 `server` 目录运行 `python -m pytest`，或使用 `python -m pytest -c server/pyproject.toml server/tests` 指定配置。

真实接口验证脚本为 `scripts/Test-SharedAccess.ps1`，使用一次性测试邀请和独立设备记录，包含激活、临时凭证、文本、截图、语音及有道翻译。运行会产生少量模型调用；测试完成后应通过管理员 CLI 禁用测试设备。报告只记录检查结果和耗时，不记录 Key 或请求内容。

服务端配置样例是 `server/config.example.json`。实际配置、数据库、邀请码清单、测试中生成的凭证均不得提交到 Git；不要将永久千问 Key 放进安装包或客户端配置。
