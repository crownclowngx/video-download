# 桌面端 UI 开发约定

涉及界面时从 [设计基准](design/README.md) 进入，先看对应的 [效果图](design/gallery.html) 和 [交互样例](design/preview.html)。界面目标为 Avalonia，保持单窗口、顶部三项导航和页面切换，不使用 Dock 布局。

- 主题和尺寸对照 [tokens.json](design/tokens.json) 与 [设计语言](design/visual.md)。优先复用已有语义资源和 [公共组件](design/components.md)，深浅色一起检查。
- URL 与资源库复用内容选择器。站点能力决定选项，用户不选择下载引擎。登录复用 [站点账号交互](design/accounts.md)，保留触发登录的上下文。
- 原型中的模拟按钮、示例数据与窗口控制示意仅用于演示。依照 [验收用例](design/acceptance.md) 核对受影响的页面和窗口尺寸。设计变化时同步相应说明和基准图。
