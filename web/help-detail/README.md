# 帮助详情的接入方式

统一介绍页负责品牌、动效、导航和入口。这里复用应用内已有的七篇正文、搜索与会议室练习。基线为 `9a7c56d`。没有另建页面、菜单或样式，也不注册全局快捷键。

## 从介绍进入详情

在现有阅读器初始化后挂载一次。统一入口负责随宿主页面预先加载这个模块，避免点击后才请求文件。若直接使用原生模块，需由入口维护者将 `web/help-detail/index.js` 以 `/help-detail/index.js` 纳入 Host 静态文件清单和构建输出。也可打进现有脚本。

```js
import { mountHelpDetail } from './help-detail/index.js'

// reader 是既有的 #helpReader，showTopic 是 help.js 的章节切换函数。
const detail = mountHelpDetail(reader, showTopic)
detail.open('lesson', trigger, 10)
```

`trigger` 是实际触发按钮。若从其他模块接入，也能在现有目录初始化后调用 `mountHelpDetail(document)`，它通过原目录选章。两种接法共用同一份阅读状态，选择一种即可。

- 直接进入语义设计用 `terms`，直接练习用 `lesson`。操作说明可以用 `start`、`update`、`access`、`data`、`pending`，工作台示意用 `agent`。这些值对应现有 `guideStart` 等文章 ID，不需要新 URL。
- 第三个参数只在 `terms` 和 `lesson` 中使用。传入简介已选的数字 `0` 或 `10`，由原练习计算结果。省略则保留上次选择。未识别的间隔不会改变正文或练习。
- `open` 成功返回 `true`，未知章节返回 `false` 并保留当前视图。统一入口负责介绍与详情的显示切换。若阅读器已经打开，只换章节，不再叠一层对话框。
- `close()` 关闭详情对话框。原有 Esc、清除搜索和窄屏目录仍由阅读器处理。单独打开的详情关闭后会尝试将焦点还给仍可见的触发按钮。若介绍与详情共用已经打开的对话框，返回介绍由统一入口负责。不要导航离开 `/apps`、刷新或重建应用框架。

## 可直接使用的内容

**改一条规则，看看哪些结果会变。** 「语义设计」的「查看详细帮助」可打开 `terms`，也可按需要直接定位 `lesson`。

演示中让上一场会议在 10:00 结束，把最小间隔从 0 分钟切到 10 分钟。只有 10:00 和 10:09 从允许变为拒绝。09:59 始终拒绝，10:10 始终允许。点 10:09 可以看到还差 1 分钟。全部在本页演算。

## 验证范围

在仓库根运行 `node --test tests/browser/help-detail.test.mjs`。`bash build/verify.sh` 的浏览器分项也运行这两条检查，报告写入 `help-detail.xml`。沿用项目已有的 Playwright 和系统 Chrome。测试由桌面启动器启动隔离的真实 Host，在当前阅读器中调用导出的函数，检查离线选章、焦点、搜索、练习和未保存的输入。测试不替统一入口注册静态路由，也不证明介绍页上的按钮已经接好。
