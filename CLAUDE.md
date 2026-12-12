# Notes for Claude

## 先自己想办法，再找人 / Find your own way before asking the user

教训（2026-12-12，发 v3.0.0-alpha 和 v3.0.1）：会话推 tag 被拒（403）后，我连着好几次让维护者手动推 tag、删 tag、重打 tag。其实合并 PR 一直能成功，完全可以让 GitHub Actions 去打 tag，而我直到维护者说「自己想办法」才去找这条路。

- 一步被拒时，先列出自己还能走的路（合并 PR、让工作流代劳、换一个有权限的接口），一条一条试过，实在走不通才找人。
- 不要把「请你来执行这条命令」当成默认步骤。每让维护者动一次手，都要先想清楚：这一步我真的做不了吗？
- 真要找人时，一次说清剩下的全部步骤，不要让人来回跑。
- 不绕过权限检查或安全拦截：被拦住的操作，不换工具、不拆小步去完成。这里说的「想办法」，是找本来就允许的正当途径。

## 发版 / Releasing

- 合进 main 就会发版（`.github/workflows/release.yml`）：`installer/nekodrop.iss` 里的 `AppVersion` 还没有对应的 tag，并且 `CHANGELOG.md` 里有 `## v<版本> (...)` 这一节时，工作流会在这个提交上构建、打 tag、发布。不需要任何人推 tag。
- 发版步骤：改版本号（`app/client/NekoDrop.csproj`、`app/service/NekoDrop.Service.csproj`、`installer/nekodrop.iss`），写 CHANGELOG 条目，然后经 PR 合进 main。
- 版本类型由 CHANGELOG 小标题括号里的文字决定：`Stable` 发正式版；`Alpha`、`Beta` 发测试版，应用内更新不推送；其他写法发 `Preview` 预览版，预览用户会收到更新。带 `-alpha` 这类后缀的版本号，更新器一律不推送。
- 发布后只保留最新 5 个非稳定版 release；稳定版和所有 tag 都保留。
- PR 上的 CI 不构建安装包（`build.yml` 的 `installer` 任务只在非 PR 时跑）。合并之前，自己先在本地编译改动过的原生代码和 C# 项目，免得发版时才失败。
