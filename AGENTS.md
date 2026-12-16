# 工程开发约定

先读 [工程开发模式](docs/development.md)。全应用共用一个 [C# 工程](src/VideoDownload/VideoDownload.csproj)，按职责和站点组织目录与命名空间。每次先讨论当前模块的边界，再实现并同步约定。

- 遵循依赖反转。业务逻辑依赖所需能力的抽象，具体实现由 [应用启动入口](src/VideoDownload/App.axaml.cs) 统一注册，通过构造函数注入。业务类和视图模型不自行查找服务。
- 同一站点的地址识别、资源列表、下载配置、下载策略和可选的登录适配放在一起，允许复用其他实现。目前采用静态注册，暂不实现动态插件和通用下载器。
- 遵循[通用资源树与下载流程边界](docs/resource-tree.md)。公共层不假定固定层数，不按站点或展示文案分支。快捷范围、计数单位和目录选项由数据描述，队列操作由策略能力决定。
- 遵循[通用登录约定](docs/authentication.md)。建议登录可跳过，必须登录只影响依赖该身份的操作。公共层协调请求和展示，站点策略处理认证，成功后复查权限。

## 桌面端 UI 开发约定

涉及界面时从 [设计基准](design/README.md) 进入，先看对应的 [效果图](design/gallery.html) 和 [交互样例](design/preview.html)。界面目标为 Avalonia，保持单窗口、顶部三项导航和页面切换，不使用 Dock 布局。

- 主题和尺寸对照 [tokens.json](design/tokens.json) 与 [设计语言](design/visual.md)。优先复用已有语义资源和 [公共组件](design/components.md)，深浅色一起检查。
- URL 与资源库复用内容选择器。站点能力决定选项，用户不选择下载引擎。登录复用 [站点账号交互](design/accounts.md)，保留触发登录的上下文。
- 原型中的模拟按钮、示例数据与窗口控制示意仅用于演示。依照 [验收用例](design/acceptance.md) 核对受影响的页面和窗口尺寸。设计变化时同步相应说明和基准图。
