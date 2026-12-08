# Golden baseline（M0 / C2.2）

本目录是 **M0 的行为 oracle**：用上游 GitReader（未修改，commit `079ea85`）跑一遍夹具，把输出冻结成 JSON。
之后的重写以这些文件为准；差异即为"行为变了"。

## 来源

- 夹具：上游 `GitReader.Tests/artifacts/test1..6.zip`（Apache-2.0），解压后用
- 生成器：`tools/baseline`（编译**未修改**的上游源码，不引用本项目任何代码）

## 用例

| 文件 | 打开路径 |
|---|---|
| `test1.json` | `test1/` |
| `test2.json` | `test2/` |
| `test3.json` | `test3/`（空仓库之外的最小仓库：1 commit） |
| `test4.json` | `test4/` |
| `test5.json` | `test5/`（含 `.gitmodules`，子模块在 `test5/GitReader`） |
| `test5-submodule.json` | `test5/GitReader/`（`.git` 文件 + `modules/` 布局） |
| `test6.json` | `test6/root/` |
| `test6-worktree.json` | `test6/worktree/`（linked worktree） |

## 结构

```
label, gitPath, tryingPaths, remoteUrls, head, branches, tags, stashes,
commits[]（hash / parents / tree / author raw / committer raw / message）,
trees{treeHash -> root children},
status{staged,unstaged,untracked}, worktrees, headReflogs,
statusError, reflogError
```

- `author` / `committer` 用 `Signature.RawFormat`（`Name <mail> <unix> <±HHMM>`），保留原始时区。
- 所有数组显式排序；字典为 `SortedDictionary`（序数序）。
- 路径一律相对夹具根，不含机器信息、不含时间戳。

## 确定性

同一夹具连续生成两次，SHA256 相同（已验证 test1）。

## 重新生成

```powershell
# 需要上游 checkout 于 ../GitReader（或 -p:GitReaderRoot=<path>）
dotnet run --project tools/baseline -c Release -- <repoPath> <outputFile> <label> <baseDir>
```

生成完请更新 `SHA256SUMS`。
