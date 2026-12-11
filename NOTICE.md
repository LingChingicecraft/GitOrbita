# NOTICE

本文件说明 GitOrbita 的许可证、AGPLv3 的关键条款、第三方组件，以及对 GitReader 原作者的致谢。

它不是法律意见，也不是 AGPLv3 的官方译本。许可证正文以仓库根目录的 `LICENSE` 为准；如果本文件与 `LICENSE` 有冲突，以 `LICENSE` 为准。

## 1. 本项目许可证

GitOrbita 按 GNU Affero General Public License, version 3（AGPLv3）发布。

- 许可证正文：`LICENSE`
- 上游文本：<https://www.gnu.org/licenses/agpl-3.0.html>
- 项目源码：<https://github.com/LingChingicecraft/GitOrbita>

## 2. AGPLv3 关键条款导读

AGPLv3 以 GPLv3 为基础，增加了第 13 节“远程网络交互”。下面只列开发者和分发者最常遇到的部分，不替代完整许可证。

### 2.1 许可授予

在遵守许可证的前提下，AGPLv3 允许你：

- 运行本程序；
- 研究并修改本程序；
- 复制、分发本程序；
- 分发修改后的版本。

它不要求你把未分发、也未对外提供网络服务的私人修改公开。  
但一旦分发，或按第 13 节向远程用户提供服务，就会产生源码提供义务。

### 2.2 源码与目标代码

AGPLv3 区分：

- **Source Code**：修改和构建程序所需的源码；
- **Object Code**：编译后的二进制或其他非源码形式；
- **Corresponding Source**：生成、安装、运行目标代码所需的完整源码，包括相关脚本和接口定义。

分发目标代码时，必须同时提供 Corresponding Source，或者提供符合许可证要求的书面源码获取方式。

只提供“能编译的部分源码”、缺少构建脚本、安装脚本或必要接口定义，不构成完整的 Corresponding Source。

### 2.3 修改版本

分发修改版本时，需要：

- 保留原有版权声明和许可证声明；
- 明确标注修改过，并给出适当的修改日期；
- 按 AGPLv3 授权整个修改版本；
- 向接收者提供 Corresponding Source。

不能把修改版本再附加额外限制，阻止接收者行使 AGPLv3 赋予的权利。

### 2.4 网络交互：第 13 节

这是 AGPL 与 GPL 最关键的区别。

如果修改后的程序允许用户通过计算机网络远程与它交互，那么你必须向这些远程用户提供获取 Corresponding Source 的机会。

提供方式可以是源码链接、下载地址或其他符合第 13 节的方式。  
如果只是在本机运行、没有向远程用户提供交互，第 13 节不会自动触发；但分发行为仍然受第 2、3 节约束。

### 2.5 用户产品与安装信息

如果目标代码被嵌入或伴随“用户产品”分发，AGPLv3 还可能要求提供安装信息，使用户能够安装修改后的版本。  
这条是否适用，取决于具体分发形态；如果只是提供普通桌面软件安装包，应按第 6 节和第 13 节检查源码提供方式。

### 2.6 专利许可

贡献者按 AGPLv3 第 11 节授予专利许可。  
如果贡献者拥有覆盖本程序的专利，不能通过专利诉讼阻止其他被许可人行使许可证权利。

许可证不授予商标许可；项目名称、图标和作者标识不属于 AGPLv3 的授权范围。

### 2.7 终止与恢复

违反 AGPLv3 会终止许可证。  
许可证第 8 节规定了在停止侵权、收到通知后采取补救措施等情况下恢复许可的条件。是否恢复、何时恢复，以第 8 节原文为准。

### 2.8 无担保

AGPLv3 第 15、16 节明确：本程序按“现状”提供，不附带任何明示或默示担保；作者和分发者不为使用本程序造成的损失承担责任，除非法律另有规定。

### 2.9 分发时的最低检查

分发二进制包之前，至少确认：

- 包内包含 `LICENSE`；
- 包内包含本 `NOTICE.md`；
- 能提供 Corresponding Source，或给出符合许可证的源码获取方式；
- 修改过的文件有修改说明；
- 第三方组件的许可证文本随包提供；
- 如果提供网络服务，检查第 13 节的源码提供方式；
- 不删除原作者版权声明。

## 3. 第三方组件

下面列的是主要组件，不是逐文件的完整依赖清单。版本以 `Directory.Packages.props`、`Enclave/package-lock.json` 和发布包内实际内容为准。

### 3.1 运行时组件

| 组件 | 用途 | 许可证 / 说明 |
|---|---|---|
| GitReader | `Repository` 引擎的源码基础 | Apache License 2.0；版权归 Kouji Matsui；本项目有修改和裁剪，原始版权头保留 |
| Avalonia 12.2.1 | 桌面 UI 框架 | MIT |
| Avalonia.Controls.WebView 12.1.2 | 嵌入 WebView2 | MIT |
| .NET 10 / ASP.NET Core | 运行时与本地桥接 | MIT；版权归 .NET Foundation / Microsoft |
| Microsoft Edge WebView2 Runtime | 星图渲染 | Microsoft 专有运行时；按 Microsoft 的可再分发条款随包提供 Fixed Version |
| Vue 3.5 | `Enclave` 前端 | MIT |
| three.js 0.187 | 星图三维渲染 | MIT |
| Inter 字体（经 Avalonia.Fonts.Inter） | 界面字体 | SIL Open Font License 1.1；具体以包内许可为准 |

### 3.2 构建与测试工具

这些依赖不进入最终用户运行时，但参与源码构建或测试：

| 组件 | 用途 | 许可证 / 说明 |
|---|---|---|
| Vite | 前端构建 | MIT |
| @vitejs/plugin-vue | Vue 构建插件 | MIT |
| TypeScript | 前端类型检查 / 构建 | Apache License 2.0 |
| NUnit / NUnit3TestAdapter | .NET 测试 | 测试依赖；许可见包内 LICENSE |
| FsCheck | F# 属性测试 | 测试依赖；许可见包内 LICENSE |

### 3.3 GitReader 致谢

`Repository` 目录的底层 Git 读取能力来自 Kouji Matsui（[@kozy_kekyo](https://github.com/kozy_kekyo)）的 GitReader 项目：

- 上游：<https://github.com/kekyo/GitReader>
- 许可证：Apache License 2.0

GitReader 提供了对 loose object、pack、idx、refs、reflog、worktree 和 index 的底层读取能力。GitOrbita 在此基础上做了命名调整、裁剪、修复和面向本项目模型的扩展，但保留了原始版权声明。

感谢 Kouji Matsui 把这些底层细节写成可读、可测试的代码，也感谢 GitReader 的上游测试和夹具，它们让这个项目在改动底层读取时仍然有可对照的行为基线。

## 4. 第三方许可证文本

发布包应当随包附带第三方组件的许可证文本，至少包括：

- `LICENSE`（本项目，AGPLv3）；
- GitReader 的 Apache License 2.0 文本；
- Avalonia、Vue、three.js、.NET 等 MIT 组件对应的许可证文本；
- WebView2 Runtime 的 Microsoft 许可条款；
- Inter 字体的 SIL OFL 1.1 文本；
- 构建/测试工具在发布包中实际包含时的许可证文本。

如果某个组件的许可证要求保留 NOTICE 文件或特定致谢，发布时应一并保留。

## 5. 再次说明

本文件是工程侧的许可证导读，不是法律意见。

如果你准备把 GitOrbita 或其修改版本用于商业分发、SaaS、企业内部网络服务，或与 WebView2 一起重新打包，请直接阅读 `LICENSE` 的完整条文，并按需要咨询法律专业人士。
