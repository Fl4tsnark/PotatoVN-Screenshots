# 截图管理

PotatoVN 纯原生 WinUI 3 插件，自动按游戏归档 Magpie 及常见工具截图，提供相册浏览、大图灯箱与截图整理。无需 WebView2，纯本地运行，不修改宿主数据。

![PotatoVN](https://img.shields.io/badge/PotatoVN-v1.10.2%2B-638FFF?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-8.0%20WinUI%203-512BD4?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-D8A94B?style=flat-square)

## 功能

- **自动归档**：后台监视截图目录（自动读取 Magpie 配置或系统屏幕截图目录），默认识别 Magpie v0.11（`Magpie_*`）与 v0.12 窗口标题命名截图，结合游玩会话、进程与文件名归档至对应游戏子目录并按拍摄时间重命名；可在设置中切换「移动」或「复制」模式，或开启仅在游戏运行时收集 Windows 原生 / PixPin / Snipaste 等其他截图工具的文件
- **相册浏览与多选管理**：左侧导航栏「截图」入口打开，支持 16:9 截图网格与按游戏分组总览切换、收藏/待归类筛选、`Ctrl+F` 即时搜索、右键单张操作（含移回原目录），以及多选批量归属、批量收藏与批量删除
- **大图灯箱**：支持 `←`/`→` 翻页、`Delete` 删除、`Esc` 关闭，以及收藏、编辑备注、复制图片到剪贴板、修改归属、定位文件与移回原目录
- **截图整理与重复清理**：结合 [分段游玩记录](https://github.com/Fl4tsnark/PotatoVN-PlaySessions)（可选）、每日游玩时长与 30 分钟时间聚簇为历史或待归类截图生成归属建议；支持在原地查看并恢复已忽略截图、对比预览并基于全量 SHA-256 校验安全清理已归档的重复原图，或将误归档截图移回原目录

## 安装

- **插件商店**：PotatoVN → `插件` → `插件商店`，搜索 **截图管理** 安装
- **本地导入**：下载 `PotatoVN-Screenshots.pvnplugin.zip`，在 `插件` → `添加插件（本地压缩包）` 导入

## 数据存储

- 截图归档默认保存于 `%UserProfile%\Pictures\PotatoVN\Screenshots\`（可在插件设置中修改）
- 配置与索引保存于 `%UserProfile%\.potatovn-screenshot-album\`（MSIX 沙箱外，更新或重装不丢失，支持插件设置页一键打开）：
  - `settings.json`：监视目录、截图来源预设与归档模式等配置
  - `index.json`：截图归属、收藏、备注与哈希索引

## 构建

需要 Windows 10/11、.NET 8+ SDK 与本地已安装的 PotatoVN：

```powershell
powershell -ExecutionPolicy Bypass -File .\build-package.ps1 -Configuration Release
```

产物输出至 `artifacts\PotatoVN-Screenshots.pvnplugin.zip`（开发者模式加载目录位于 `dist\PotatoVN-Screenshots\`）。

## 许可

[MIT License](LICENSE)
