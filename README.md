# CS2 BigHeadMode (CounterStrikeSharp)

在社区服/自建服强行开启 CS2 官方“大头模式”变异器（`CCSGameRules::m_nActiveMutators` 第 0 位），并按玩家实时 K/D 动态缩放头部尺寸（`CCSPlayerPawn::m_flBigHeadScale`）。

## 特性

- **原生变异器触发**：不依赖第三方模型或骨骼 Hack，直接激活 CS2 引擎内置大头变异器并走原生网络同步。
- **实时 K/D 动态缩放**：击杀或重生后自动更新头部倍率（平滑幂函数：`BaseScale * ((Kills + KdSmoothing) / (Deaths + KdSmoothing)) ^ KdExponent`）。
- **兼容 MatchZy / 回合重置**：在地图加载、热身结束、`mp_restartgame` 与每回合开始时自动维持变异器标志位。
- **无需等待 CSS PR #1478**：使用 `Schema.GetRef` 动态访问服务端 Schema，兼容现有 `CounterStrikeSharp.API` 编译。

## 管理员指令

默认需要 `@css/generic` 权限（服务端控制台 / RCON 免权限，可在配置中修改）：

| 控制台指令 | 聊天框指令 | 说明 |
| --- | --- | --- |
| `css_bighead [on\|off\|toggle\|status]` | `!bighead` | 开启、关闭大头模式或查看当前状态 |
| `css_bighead_kd [on\|off\|toggle]` | `!bighead_kd` | 开启或关闭按实时 K/D 动态缩放 |
| `css_bighead_scale <目标> <倍率\|reset>` | `!bighead_scale` | 手动锁定目标（`@all`/`@ct`/`@t`/`@me`/`#userid`/名字）头部倍率，填 `reset` 恢复 K/D 自动计算 |

## 安装与构建

1. 安装 .NET 10 SDK（CounterStrikeSharp `1.0.381` 目标框架为 `net10.0`）后在仓库根目录执行：
   ```bash
   dotnet build -c Release
   ```
2. 将编译生成的 `bin/Release/net10.0/BigHeadMode.dll` 放入服务器目录：
   ```text
   game/csgo/addons/counterstrikesharp/plugins/BigHeadMode/BigHeadMode.dll
   ```
3. 首次加载后会在 `game/csgo/addons/counterstrikesharp/configs/plugins/BigHeadMode/BigHeadMode.json` 自动生成配置文件。
