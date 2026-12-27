# 原生界面外观

在「更多 → 外观」调整 WinUI 主题、窗口材质、字体、字号、强调色和辅助功能。切换主题或磨砂效果会立即更新窗口。编辑样式后点击「应用样式」，部分控件需要重新打开页面才能更新。要恢复默认字体、字号和强调色，点击「填入默认值」再应用。

- 强调色接受 `#RGB` 或 `#RRGGBB`。留空使用默认色。
- 字体填写本机安装的字体名。留空时使用默认字体。字号提供小、标准、大和特大四档。
- 磨砂背景优先使用桌面 Acrylic，无法启用时尝试 Mica。关闭透明效果、使用系统高对比度主题或设备不支持时，窗口使用不透明背景。省电、失焦和远程桌面可能影响显示效果。
- 「自定义侧栏」可调整页面顺序和可见性。被隐藏的页面可以从「更多」进入。

## 从旧版迁移

旧版的 `customCss` 和 `customCssEnabled` 字段保留在 `ui-style.json` 中。WinUI 不解析网页 CSS，旧版 CSS 变量、试用确认条与临时停用 CSS 快捷键仅适用于 [tauri-legacy](https://github.com/RoaycL/Murge/tree/tauri-legacy)。

## 保存位置

| 内容 | 安装版位置 | 配置备份 |
| --- | --- | --- |
| 强调色、字体、字号及旧版 CSS 字段 | `%APPDATA%\<appId>\ui-style.json` | 包含 |
| 主题、窗口材质与辅助功能 | `%LOCALAPPDATA%\<appId>\winui-appearance.json` | 不包含 |
| 侧边栏布局 | `%LOCALAPPDATA%\<appId>\winui-sidebar.json` | 不包含 |
| 活动页卡片布局 | `%LOCALAPPDATA%\<appId>\activity-layout.txt` | 不包含 |

`<appId>` 取自 `brand.config.json`。样式字段由 `desktop-core/src/ui_style.rs` 校验，`winui/Desktop/Ui.cs` 应用字体与强调色，窗口材质和主题逻辑位于 `winui/Desktop/WindowAppearance.cs`。
