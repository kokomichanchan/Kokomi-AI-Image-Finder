<p align="center"><img src="docs/images/banner.png" alt="扣扣米原图检索器"></p>

<p align="center">
<b>整理 AI 生成图片和 QQ 聊天图片的本地工具</b><br>
几十万张图里秒搜提示词 · 压缩图找回原图 · 小番茄混淆自动还原 · 手机上也能翻
</p>

<p align="center">
<a href="https://github.com/kokomichanchan/Kokomi-AI-Image-Finder/releases/latest"><b>⬇ 下载（GitHub）</b></a>
&nbsp;·&nbsp;
<a href="https://gitee.com/kokomichan/Kokomi-AI-Image-Finder/releases"><b>⬇ 下载（Gitee 国内镜像）</b></a>
&nbsp;·&nbsp;
<a href="docs/使用说明.md"><b>📖 使用说明</b></a>
</p>

<p align="center">免费 · <a href="LICENSE">开源（GPL-3.0）</a> · Windows 10 / 11 · 所有数据只在你自己的电脑上</p>

![扣扣米原图检索器主界面](docs/images/main.png)

## 有什么功能

<img src="docs/images/detail.png" width="330" align="right" alt="提示词和参数">

- 🏷️ **认出每张图是什么画的**：NovelAI、ComfyUI、WebUI、SwarmUI、Fooocus、Midjourney……藏在像素里的参数也读得出，可以按来源、模型、时间、文件夹筛选
- 📝 **提示词和参数**：正向、负向、角色词分开，权重上色，带 token 数，一键复制
- 🎛️ **认出 NAI 怎么出的图**：图生图、局部重绘、放大增强、精准参考、Vibe，都能单独筛出来
- 🔎 **搜提示词**：`pink hair, -nsfw`、`"完整标签"`，可以只搜正向或负向
- 🧩 **找相似图 / 找原图**：压缩过、转过、翻转过的图，一秒找回带参数的原图
- 🗂️ **认出相同的图**：同一张图存了好几份也能归到一起；没有参数的那份，会借用带参数的那份
- 🪄 **同提示词**：一键列出用同一份提示词出的其它图，对比种子和步数
- 🍅 **小番茄混淆**：收到的混淆图自动还原，也能一键生成混淆图
- 🖱️ **拖图看参数**：把图拖进网页就能看，还会找出图库里相同、相似、同提示词的图；拖出去的是带参数的原图
- ⭐ **星标**：收藏喜欢的图，按收藏时间排
- 🚫 **过滤图**：参数被换成 `👻👻👻`、`Cleaned` 这类占位内容的图，可以单独收起来
- 🗑️ **删除和回收站**：删错了一天内能还原
- 🙈 **隐私模式**：旁边有人时，一键把所有图片模糊掉
- 📱 **手机上看**：同一个 Wi-Fi，手机浏览器扫个码就能翻电脑里的图库；也有[安卓 App](https://github.com/kokomichanchan/Kokomi-AI-Image-Finder-Android)（[Gitee 镜像](https://gitee.com/kokomichan/Kokomi-AI-Image-Finder-Android)）
- 💬 **QQ 聊天图片**：自动找到 QQ 的图片位置；配合 QCE 还能看到每张图是谁、在哪个群发的
- ⚡ **快**：37 万张的图库，切换只要几秒

<br clear="right">

## 看几张图

**找相似图**：压缩过、转了 90°、左右翻转的都找得到

![找相似图](docs/images/similar.png)

**小番茄混淆**：群里收到的混淆图，自动还原

![小番茄混淆前后对比](docs/images/tomato.png)

**手机上翻电脑里的图库**

![手机上看电脑里的图库](docs/images/phones.png)

## 下载安装

1. 在 [GitHub](https://github.com/kokomichanchan/Kokomi-AI-Image-Finder/releases/latest) 或 [Gitee](https://gitee.com/kokomichan/Kokomi-AI-Image-Finder/releases) 下载 `Kokomi-AI-Image-Finder-Setup-v版本号.exe`，双击安装。
2. 打开后按引导选「QQ 聊天图片」或「图片文件夹」，点「扫描 / 刷新」。
3. Windows 提示「已保护你的电脑」时，点「更多信息」→「仍要运行」（程序没有购买数字签名）。

界面在浏览器里打开，推荐 Chrome 或 Edge。详细用法、常见问题见 **[使用说明](docs/使用说明.md)**。

## 其它

- **可选搭配**：[Tiefsee](https://github.com/hbl917070/Tiefsee4)（看图软件，连续翻看筛选结果）、[QCE](https://github.com/shuakami/qq-chat-exporter)（导出 QQ 聊天记录，用来显示发图的人）。不装也能用。
- **隐私**：不上传任何东西，唯一的联网是检查更新，可以关掉。手机访问默认关闭，只在你家的 Wi-Fi 里、配对后才能连。
- **开源**：[GPL-3.0](LICENSE)。源码在 `src/`（后台）和 `web/`（网页），双击 `一键部署更新.bat` 就能自己编译。图标和介绍图里的扣扣米形象版权归原作者，不在开源授权范围内。
- **反馈**：在 [Issues](https://github.com/kokomichanchan/Kokomi-AI-Image-Finder/issues) 里提，附上程序文件夹里的 `运行日志.log`（已自动打码）。
- **开发者**：kokomichanchan（作者）、Claude（Anthropic 的 AI，参与编写和审查代码、文档）、[Gemini](https://github.com/gemini-code-assist)（Google 的 AI，参与协助开发与维护）、[Codex](https://github.com/openai/codex)（OpenAI 的 AI，参与协助开发与维护）

> 截图里的图片是演示用图，提示词和参数是演示数据。
