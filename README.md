# 拾流 · 通用课程下载器

「拾流」是暂用名。桌面应用使用 C#、.NET 10 和 Avalonia，当前启动后显示一个空白窗口，业务功能将逐项讨论和实现。

## 运行桌面应用

安装 .NET 10 SDK 后，在仓库根目录执行以下命令。

```powershell
dotnet build
dotnet run --project src/VideoDownload
```

也可用 IDE 打开 [VideoDownload.slnx](VideoDownload.slnx)。开发前请阅读 [工程开发模式](docs/development.md)。

## 体验设计原型

**[效果图册](design/gallery.html)　·　[交互原型](design/preview.html)　·　[设计与开发指南](design/README.md)**

本地用桌面浏览器打开 HTML 即可，无需安装依赖。代码托管网站若只显示 HTML 源码，可直接查看 [PNG 原图](design/screens/)。

![下载队列](design/screens/queue.png)

## 从这里体验

1. 在下载队列点「示例 → 哔哩哔哩 · 合集与分 P」。依次点「仅当前 P」「整条视频」「整个合集」，文件数从 3 变成 7 再变成 17。
2. 在资源库进入「SLMath → 2025 → 图与网络中的谱方法」，选择 01、02、05，对比「下载所选」和「仅下载讲义」。
3. 在队列点「示例 → 多条链接」，按站点补登录。也可在上一步选择三场报告，点「加入队列 → 先下载 3 个文件」，预览只提交公开讲义的结果。
4. 在「设置 → 全部站点与账号」模拟下载中登录过期。在队列里点「重新登录」，尝试超时、重试和成功。刷新页面可复位。

以上步骤仅适用于离线原型。示例不会向外部平台提交信息，桌面应用尚未实现登录、URL 解析、网络下载和历史持久化。

## 开发时查阅

| 要完成的工作 | 入口 |
| --- | --- |
| 还原页面与状态 | [29 张效果图及复现说明](design/gallery.html) · [页面流程](design/flows.md) |
| 设置全局主题 | [设计语言](design/visual.md) · [颜色和尺寸](design/tokens.json) · [矢量资源](design/assets/) |
| 实现公共控件 | [组件及 Avalonia 映射](design/components.md) |
| 设计公共解析、选择和下载流程 | [通用资源树与下载流程边界](docs/resource-tree.md) |
| 接入站点登录 | [通用登录能力与站点策略](docs/authentication.md) · [账号交互](design/accounts.md) |
| 新增平台、资源类型或登录方式 | [资源选择规则](design/flows.md) · [站点登录](design/accounts.md) |
| 开发 B 站下载适配器 | [范围、流程与分阶段验收](docs/bilibili-download-adapter.md) |
| 核对改动 | [验收用例](design/acceptance.md) |
