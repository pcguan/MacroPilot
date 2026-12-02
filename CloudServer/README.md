# MacroPilot 账户与手动同步服务

客户端仍以本地方案为主。账户和云端服务是可选能力；未登录、断网、服务器故障不会阻止本地保存与动作执行。只同步用户明确选择的方案，不同步设备设置、主题、日志或凭据。

## NAS 部署

客户端固定入口为 `https://nas.pcguan.cn/macropilot/api/`。更新文件继续放在原 `/macropilot/` 静态目录，服务端放在 NAS 的 `/vol3/1000/HDD2/tool/docker/nginx/macropilot-service/`，数据库放在其 `data/` 下，**不在 nginx 的 html 目录内**。

1. 上传本目录的 `app.py`、`admin.py`、`requirements.txt`、`Dockerfile` 和 `compose.yaml`。
2. 创建 `data/`，所有者 `1000:1000`、权限 `700`。
3. `docker compose build --build-arg HTTPS_PROXY=http://192.168.33.9:7890 --build-arg HTTP_PROXY=http://192.168.33.9:7890 && docker compose up -d`。构建网络使用 host，以访问 NAS 的代理；运行容器仍使用独立桥接网络。容器用独立默认桥接网络，仅发布到 `127.0.0.1:18726`，无需占用 shared-net 地址。
4. 在现有 nginx 的 NAS HTTPS server 块加入下列位置；备份配置，原地写入（保留 bind-mount inode），执行 `nginx -t` 后 reload，不重建 nginx。

```nginx
location ^~ /macropilot/api/ {
    proxy_pass http://127.0.0.1:18726/;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-Proto $scheme;
    client_max_body_size 17m;
    proxy_connect_timeout 5s;
    proxy_read_timeout 45s;
    proxy_send_timeout 45s;
    proxy_request_buffering on;
    proxy_buffering on;
    add_header Cache-Control "no-store" always;
}
```

身份使用随机 256 位令牌，服务端只保存令牌 SHA-256，30 天到期。密码使用独立随机盐的 PBKDF2-SHA256（600,000 次）。所有方案查询、更新和删除均按账户过滤；更新/删除必须提供 `If-Match: "版本号"`，并在 SQLite 写事务内检查。相同上传重试可识别为已完成请求。

自助注册限每 IP 每小时 5 次；账户接口限每 IP 每 15 分钟 60 次，登录再限每用户名每 15 分钟 20 次；已登录操作每账户每分钟 180 次。默认最多 1,000 个账户，可通过 `MAX_USERS` 调整。每账户上限 100 个方案、128 MiB，单方案 8 MiB。限制在数据库中维护，跨 worker 及重启生效。

容器不运行代码执行或宏引擎。上传只保存 JSON；不接受任意文件路径或解压缩包。PNG 内容随方案传输；服务端检查编码和 PNG 签名，客户端再检查内容 SHA-256 与方案结构。用户需在导入后核对屏幕、窗口及动作，下载不自动执行。

## API

- `POST /auth/register`、`POST /auth/login`：`{username,password}`。
- `GET /auth/me`、`POST /auth/logout`。
- `POST /auth/password`：`{password,newPassword}`，返回新会话并撤销其他会话。
- `GET /plans`：返回当前账户的条目、版本、时间、大小、SHA-256。
- `GET /plans/{id}`：返回 `{metadata,payload}`，payload 为自包含方案 JSON 字符串。
- `PUT /plans/{id}`：`{payload}`；新建时 `If-Match: "0"`，更新时传已读取版本。
- `DELETE /plans/{id}`：携带已读取版本，不影响其他设备本地副本。
- `GET /health`：无用户信息的健康检查。

除注册、登录、健康检查外均要求 `Authorization: Bearer <token>`。不使用 Cookie，不开放跨域，不记录请求正文或 Authorization。客户端登录令牌和用户主动选择保存的密码通过 DPAPI 按 Windows 用户加密；用户名和密码不会写入方案。自动登录仅由客户端在打开云端窗口时执行，服务端接口不变。

## 备份与恢复

使用 SQLite backup API 创建一致性备份，不能只复制正在写入的主数据库而遗漏 WAL：

```sh
docker exec macropilot-cloud python -c "from pathlib import Path; Path('/data/backups').mkdir(exist_ok=True)"
docker exec macropilot-cloud python admin.py backup /data/backups/manual.sqlite3
```

备份含账户和方案，应保留在受限目录，另存到受控备份介质。命令拒绝覆盖已有备份。恢复前停止容器，保留旧数据库和 WAL/SHM，再从一致性备份恢复主数据库；修正 uid/gid 为 1000 后启动并验证。当前不自动设置备份计划。

没有邮箱找回；NAS 管理员可以在交互终端恢复密码（密码隐藏输入，不放命令行）：

```sh
docker exec -it macropilot-cloud python admin.py reset-password USERNAME
```

此操作使该用户所有会话失效。默认没有 Web 管理端，也没有账户间共享。

## 验证与发布

```sh
python -m venv .venv
.venv/bin/pip install -r requirements.txt
.venv/bin/python -m unittest discover -s tests -v
```

客户端回归在 `MacroPilot.Tests/CloudSyncTests.cs` 和 `CloudLayoutTests.cs`。服务先通过测试和健康检查，再开放反代；客户端按仓库 RELEASE.md 构建和发布。服务故障可撤下 API location、停止独立容器，本地客户端与现有更新静态目录继续使用。
