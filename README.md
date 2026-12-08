# GitOrbita

> 构建说明。功能、截图与项目简介待补。

## 环境要求

| 用途 | 需要 |
|---|---|
| 构建 C# | .NET 10 SDK（`global.json` 锁定 `10.0.100`，`latestFeature` 允许 10.0.x） |
| 构建前端（Enclave） | Node.js LTS（见下） |
| 运行 | 无：自包含发布，随包携带 WebView2 Fixed Version |

## ⚠️ Visual Studio 2022 打不开

本项目目标框架为 **`net10.0`**。Visual Studio 2022 官方最高支持 .NET 9，打开解决方案会报 `NETSDK1045`（或提示找不到指定 SDK）。

可以用的：

- Visual Studio 2026
- JetBrains Rider
- VS Code + C# Dev Kit
- **命令行（推荐）**：`dotnet build` / `dotnet test`

`GitOrbita.sln` 只是 `dotnet` 的工程清单，不是 VS 专用文件——保留它是为了让 CLI 与 CI 有一个统一入口。

## 获取 Node.js

构建前端需要 Node.js。**它只在构建期使用，运行时不包含 Node。**

- 官网：<https://nodejs.org/>（下载 LTS 版本）
- 版本以 `Enclave/package.json` 的 `engines` 为准（Enclave 工程建立后固定）

## 编译

```powershell
# 1. C# 主工程
dotnet build GitOrbita.sln -c Release

# 2. 测试
dotnet test GitOrbita.sln -c Release

# 3. 前端（Enclave 工程建立后）
cd Enclave
npm ci
npm run build
```

发布时 `Enclave/dist` 会被嵌入桌面包；**缺失则构建失败**，不会产出一个没有星图的包。

## 目录

```
GitOrbita/
├── Repository/      # 仓库读取引擎（内化的 GitReader 源码）
├── tools/           # 开发工具与布局校验脚本
├── GitOrbita.sln
└── global.json
```

`History/`、`Worldline/`、`Exam/`、`Layout/`、`Protocol/`、`Desktop/`、`Enclave/`、`docs/` 按需增量添加。
