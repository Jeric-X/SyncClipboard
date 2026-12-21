# [SyncClipboard](https://github.com/Jeric-X/SyncClipboard) 独立服务端 | Dedicated server

## 首次启动 | First start

新安装没有默认账号。首次启动前，在宿主机设置以下两个环境变量。用户名不能包含冒号，密码可以包含冒号。为兼容现有桌面客户端，请使用 ASCII 字符。通过公网连接时请配置 HTTPS。

New installations have no default login. Set both environment variables on the host before first start. A username cannot contain a colon, but a password can. Use ASCII characters for compatibility with existing desktop clients. Use HTTPS over public networks.

```bash
# Bash
IFS= read -rp "Username: " SYNCCLIPBOARD_INITIAL_USERNAME
IFS= read -rsp "Password: " SYNCCLIPBOARD_INITIAL_PASSWORD
echo
export SYNCCLIPBOARD_INITIAL_USERNAME SYNCCLIPBOARD_INITIAL_PASSWORD
```

在 `docker-compose.yml` 所在目录运行 `docker compose up -d`，或使用以下命令。请将宿主机目录换成自己的持久化目录，确保容器可写。

Run `docker compose up -d` next to `docker-compose.yml`, or use the following command. Choose a persistent host directory writable by the container.

```bash
docker run -d \
  --name=syncclipboard-server \
  -p 5033:5033 \
  -v /data/syncclipboard-server:/app/data \
  -e SYNCCLIPBOARD_INITIAL_USERNAME \
  -e SYNCCLIPBOARD_INITIAL_PASSWORD \
  --restart unless-stopped \
  jericx/syncclipboard-server:latest
```

直接运行发布包时，在同一终端执行 `dotnet SyncClipboard.Server.dll --contentRoot /path/to/data`，指定已创建的可写数据目录。

For a standalone installation, run `dotnet SyncClipboard.Server.dll --contentRoot /path/to/data` in the same shell with an existing writable data directory.

## 凭据与重启 | Credentials and restarts

服务启动时在数据目录（容器内为 `/app/data`）的 `server-settings.json` 中保存用户名和带盐密码哈希。确认能登录后，执行以下命令清除当前终端中的变量。Docker 会保留创建容器时的环境变量，请保留数据卷，使用同一目录重新创建容器，去掉上面的两个 `-e` 参数。使用 Compose 时，清除变量后运行 `docker compose up -d --force-recreate`。

The server stores the username and salted password hash in `server-settings.json` in the data directory (`/app/data` in Docker). Once login works, unset the variables below. Docker retains the container's original environment. Recreate it with the same volume and no `-e` flags, or run `docker compose up -d --force-recreate` after unsetting the variables.

```bash
unset SYNCCLIPBOARD_INITIAL_USERNAME SYNCCLIPBOARD_INITIAL_PASSWORD
```

已有该文件时，修改环境变量不会重置密码。文件损坏时服务会停止启动，请修复文件或从备份还原。请保护数据目录及备份。

Once the file exists, changing environment variables will not reset the password. If the file is invalid, startup stops. Repair it or restore a backup. Protect the data directory and backups.

## 已有部署 | Existing installations

已有部署请保留原配置。没有新凭据文件且未提供首次设置变量时，服务优先使用原有的 `SYNCCLIPBOARD_USERNAME` 和 `SYNCCLIPBOARD_PASSWORD`，其次使用 `appsettings.json` 中的 `AppSettings.UserName` 和 `AppSettings.Password`。请提供完整的一对凭据。本版本不会自动迁移旧配置。

Keep your existing configuration when upgrading. Without a credentials file or initial variables, the server uses the existing `SYNCCLIPBOARD_USERNAME` and `SYNCCLIPBOARD_PASSWORD` pair first, then `AppSettings.UserName` and `AppSettings.Password` in `appsettings.json`. Both values are required. This version does not automatically migrate legacy credentials.

## 服务端配置 | Server configuration

在数据目录的 `appsettings.json` 中配置监听端口等选项。以下示例监听容器内的 5033 端口。

Configure the listening port and other options in `appsettings.json` in the data directory. This example listens on port 5033 inside the container.

```json
{
  "Kestrel": {
    "Endpoints": {
      "Http": {
        "Url": "http://0.0.0.0:5033"
      }
    }
  }
}
```

----

- Readme Written by [Atlantis-Gura](https://github.com/Atlantis-Gura)
