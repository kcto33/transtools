# 气泡皮肤制作指南

在“设置 → 气泡样式”中，翻译气泡与历史粘贴气泡可分别选择皮肤，共用自制皮肤列表。

## 在界面中制作

1. 选择预设皮肤，或直接调整颜色、字体、字号、圆角、内边距和最大宽度。
2. 可选：点击“背景图片”选择 PNG、JPG 或 BMP，通过“图片不透明度”调整图片与背景色的混合程度。图片会居中裁切以填满气泡，并随气泡尺寸变化。
3. 填写皮肤名称，点击“存为皮肤”。同名皮肤会自动追加编号，已有皮肤不被覆盖。
4. 点击“保存设置”，保留当前外观和皮肤列表。之后打开的气泡使用新样式。
5. 可点击“导出皮肤”分享当前样式；另一台电脑通过“导入皮肤”即可使用。

“移除图片”只移除当前样式中的图片，不删除源文件。“重置”恢复当前气泡的默认外观，不清除自制皮肤库。未点击“保存设置”就关闭设置窗口时，本次修改不会保存。

## 手工编写 JSON

将以下内容保存为 UTF-8 编码的 `my-skin.bubble-skin.json`，然后在界面中导入：

```json
{
  "Version": 1,
  "Name": "我的蓝色皮肤",
  "Appearance": {
    "BackgroundColor": "#EEF5FF",
    "TextColor": "#183153",
    "BorderColor": "#A9C8F0",
    "FontFamily": "Microsoft YaHei UI",
    "FontSize": 16,
    "CornerRadius": 12,
    "Padding": 16,
    "MaxWidthRatio": 0.45,
    "BackgroundImageBase64": null,
    "BackgroundImageOpacity": 1
  }
}
```

| 字段 | 取值 |
| --- | --- |
| Version | 当前为 `1` |
| Name | 1–60 字，不能全部为空白 |
| BackgroundColor / TextColor / BorderColor | WPF 颜色，如 `#RRGGBB` 或 `#AARRGGBB`，后者包含透明度 |
| FontFamily | 系统字体名称；未安装的字体由 Windows 回退显示 |
| FontSize | 10–24 DIP |
| CornerRadius | 0–20 DIP |
| Padding | 4–24 DIP |
| MaxWidthRatio | 0.2–0.8，占屏幕宽度的比例 |
| BackgroundImageBase64 | 可省略或为 `null`；图片文件字节的 Base64 文本，不带 `data:` 前缀 |
| BackgroundImageOpacity | 0–1；`0` 显示背景色，`1` 完整显示图片 |

皮肤文件最大 6 MB。图片文件最大 4 MB，宽高分别不超过 4096 像素。推荐先在界面中添加图片再导出，避免手工处理 Base64。

导出的文件只包含皮肤名称、版本及外观参数。图片嵌入文件，不依赖原图片路径；不会包含翻译服务密钥。自制皮肤和当前外观保存在应用已有的 `%AppData%\transtools\settings.json` 中。
