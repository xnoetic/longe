# 给 Agent 的白瓷说明

只输出一条 A2UI v1.0 的 createSurface JSON 消息。只使用下列 27 个组件和 4 个函数。不要输出代码围栏、脚本、HTML 或外部资源地址。

一个例子，12 个名额来了 14 人。

```json
{
  "version": "1.0",
  "createSurface": {
    "catalogId": "https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
    "surfaceId": "seats",
    "dataModel": {
      "used": 14,
      "total": 12
    },
    "components": [
      {
        "id": "root",
        "component": "Progress",
        "label": "周二下午",
        "value": {
          "@path": "/used"
        },
        "max": {
          "@path": "/total"
        },
        "unit": "人"
      }
    ]
  }
}
```

- `catalogId` 固定为示例里的值。组件放在同一数组里，通过 id 关联。每个 id 唯一，必须有且只有一个 root。所有组件都从 root 可达，不可循环。
- 初始数据和用户将要修改的值都在 `dataModel` 给出。路径从 / 开始。行模板内可引用本行字段，其他位置写绝对路径。每行都提供引用的字段，缺数写 null。
- 按钮只声明 `action.event`，提供 `name`、用户能看到的 `userMessage` 和可选的 `context`。宿主决定怎样处理。不要收集凭据、调用接口或表示已经审批。
- 不要求 `sendDataModel`，不使用扩展、多目录、增量消息或未列出的函数。界面文字、算式、按钮均按普通数据处理。

## 一张界面，一件事

### 先选要做的事

- 拖着试。把结果放在最上面的 Stat，设 main 为 true。下方用 Slider 调整条件，金额和年限变化时现算月供。
- 比较再选。Table 把同一属性排在一列，数字列用 bar 标长度，best 写 min 或 max。确实要选择时再加 Choice 和一个按钮。
- 一件件勾。Checklist 记录每项的完成状态，Progress 汇总同一份数据。让勾选立刻改变进度。
- 排时间。有起止就画 Timeline，按星期或人分行。只知道先后就用 Steps，能确定钟点再写 time。
- 看够不够。单个名额用 Progress，多项预算用带 capField 的 BarChart。要看构成用 Share，要看连续变化用 LineChart。
- 填一张表。把同一件事的字段放在一起，注明单位和范围。需要填写的条件同时约束按钮。按钮下方展示将交给宿主的话。

### 再排主次

- 先讲看得出的结论，再放主图和必要的细节。结果已经是一项醒目的数字时，省掉重复标题。整张界面最多一个主数字和一个主按钮。
- 需要对照的内容并排，窄了换行。用 Card 给一组内容起短标题，不在 Card 里再套 Card。不同视角的内容用 Tabs 切换。
- 结论会随操作变化，就用绑定或公式。数据没说的原因不要猜，缺失值写 null，零仍写 0。小数保留到用户能据此做判断的位数，数字带单位。

### 让形状表达数值

- 24 个以内能数清的名额一格一个。多出的部分伸出槽口，旁边写清超过多少。连续的量用釉面长度表示。
- 折线的纵轴从零开始时才铺釉。只比较小幅变化时留一条线。两段安排相撞时，只把重叠的时长标橙色。
- 能按、能拖的地方凸起，容纳数值的地方下凹，阅读内容放在平面上。光从左上来。朱砂留给主操作，警示同时要有文字。

### 最后读一遍

把每个标题、提醒和按钮对回数据。当前值取最后一项，最低值取最小一项。换一个输入，结论也要跟着变。填写、勾选、拖动只改本地值。点击只提出请求，不表示已经付款、报名或得到授权。

## 组件

每项都写 `id` 和 `component`。`D` 表示直接给出的值、`{"@path":"/数据路径"}` 或 `{"@call":"函数名","args":{}}`。模板中的相对路径以当前行为起点。

`Where` 是 `[{field, op, value}]`。可用 `eq ne lt lte gt gte contains`，多条同时满足。筛选值为空时忽略该条。

- `Column` 从上到下排几块内容。`{children:[id] 或 {componentId,path}, gap?:sm|md|lg}`
- `Row` 横着排几块，放不下自动换行；几个数字、几个按钮、几个输入并排时用。`{children:[id] 或 {componentId,path}, gap?:sm|md|lg, align?:center|end|between, grow?:bool 均分宽度}`
- `Grid` 一组同样大小的格子，例如几个方案、几个人。`{children:[id] 或 {componentId,path}, min?:每格最窄像素}`
- `Card` 一块内容加个小标题；并排时中间会刻一道缝。`{title?:D, child:id}`
- `Tabs` 同一处切换几页内容，例如按天、按类别。`{tabs:[{title:D, child:id}]}`
- `Divider` 分隔线。`{}`
- `Text` 一段文字或标题。`{text:D, variant?:title|heading|body|caption}`
- `Tag` 一两个词的状态或分类。`{text:D, tone?:neutral|good|warn|bad}`
- `Notice` 要人注意的一句话：提醒、结论、警告。`{text:D, tone?:neutral|good|warn|bad}`
- `Fields` 一个对象的几项资料：名称对内容。`{items:[{label:D, value:D}]}`
- `Stat` 一个要突出的数字；整张界面最要紧的那一个加 main:true，会画成一排转鼓，改了数会滚过去。`{label:D, value:D, unit?:文字, note?:D, tone?, main?:bool 一张界面最多一个}`
- `Progress` 占了多少、完成了多少：总数 24 以内摆成一格一格的块，空位和超出都看得见；数大或百分比画成一道釉。`{label?:D, value:D, max?:D 总数或上限，不写就当百分比, unit?:文字}`
- `Share` 一个总数由哪几份拼成：钱、时间花在哪；最多五份，再多的并成其他。`{rows:{"@path"}, labelField, valueField, unit?:文字}`
- `Table` 几行几列要对着看的资料；可筛选、排序。要比大小的数字列用 kind:bar，会在数字下面刻一道量槽。`{rows:{"@path"}, columns:[{field, title, kind?:text|number|bar|tag, best?:max|min 标出这一列最好的一个}], where?:Where, sort?:{field, desc?}, limit?, emptyText?}`
- `BarChart` 比较几项的大小；写了 capField 就是「花了多少、上限多少」，超出会冒出槽口。`{rows:{"@path"}, labelField, valueField, capField?:每项的上限字段, unit?:文字, mark?:max|min 把最大或最小的一根标出来, line?:{value:D, label:文字} 横着画一条目标线}`
- `LineChart` 看随时间的变化；可以移到任意一点读数。`{rows:{"@path"}, labelField, valueField, unit?:文字, line?:{value:D, label:文字} 横着画一条目标线}`
- `Steps` 有先后的几步：行程、流程、进展。写了钟点，珠子之间的远近就是隔了多久。`{items:{"@path"} 或 [{title, time?:如 9:30, text?, state?:done|now|todo}]，用数据时每行就是这几个字段}`
- `Timeline` 谁在哪段时间做什么：一周安排、几个人的空档、几天的活动；块的位置和长短就是时段，撞上的会标出来，也会写明撞了多久。`{rows:{"@path"}, labelField, startField, endField, laneField?:分成几行，如星期、人名}，起止写 9:30 这样的钟点或 2026-01-31 这样的日期`
- `TextField` 让人填文字。`{label:D, value:{"@path"}, multiline?:bool, placeholder?, "@checks"?}`
- `NumberField` 让人填一个数，两头有加减。`{label:D, value:{"@path"}, unit?:文字, min?, max?, step?, "@checks"?}`
- `DateField` 选一个日期。`{label:D, value:{"@path"} 存成 2026-01-31, "@checks"?}`
- `Select` 从一串选项里选一个，选项多时用；点开是往下拉的抽屉。`{label:D, value:{"@path"}, options:[{label,value}] 或 {path,labelField,valueField}, "@checks"?}`
- `Choice` 几个摆在明面上的选项里选一个或几个；每项可带一句说明。`{label:D, value:{"@path"}, options:[{label,value,text?}] 或 {path,labelField,valueField,textField?}, multiple?:bool, "@checks"?}`
- `Switch` 开或关、要或不要。`{label:D, value:{"@path"}}`
- `Slider` 拖着试：改一个数，看别的数跟着变。`{label:D, value:{"@path"}, min, max, step?, unit?:文字}`
- `Checklist` 一件件勾掉的清单。`{items:{"@path"}, textField, doneField, groupField?:按这个字段分组}`
- `Button` 点一下把显示的话交给宿主，这次点击不等于授权。一张界面最多一个 primary。`{label:D, variant?:primary|default, action:{"event":{"name":"动作名","userMessage":"要交给宿主的原话"}}, "@checks"?}`

## 函数与检查

```text
"@checks" = [{"condition":{"@call":"required","args":{"value":D}}, "message":"没过时的提示"}]，适用于 TextField、NumberField、DateField、Select、Choice 和 Button。输入后显示提示，未通过时按钮不可用
函数 {"@call":"名字","args":{...}}，尽量只用一层，别嵌套：
calc{expr:"算式"}：名字直接写数据路径，用点连，列表里的一列就写 列表.字段。例：
  "round(avg(days.h),1)"  "sum(rows.v)-sum(rows.cap)"  "count(items.done)"  "count(days.h>=8)"  "ui.w*10000*(1+ui.r/1200)^(12*ui.y)"
  可以用 + - * / ^ % 括号 比较 && ||，round(x,位) fix(x,位 固定小数) abs floor ceil sqrt if(条件,甲,乙) 或 条件 ? 甲 : 乙，count sum avg min max first last（现在的值是最后一行，用 last，不用 min 或 max）
formatString{value:"还剩 ${count(items)-count(items.done)} 件"}：${} 里也是算式
required{value:D}  length{value:D,min?,max?}
```

## 可直接使用的完整样例

- [月供试算](../examples/loan.json) · Column、Stat、Slider、Row、Notice
- [十二月花销](../examples/budget.json) · Column、Grid、Stat、Card、BarChart、Share
- [一周安排](../examples/schedule.json) · Column、Text、Timeline
- [搬家清单](../examples/moving.json) · Column、Progress、Checklist、Divider
- [面谈与说明会](../examples/progress.json) · Column、Tag、Steps、Card、Progress
- [十二周体重](../examples/weight.json) · Column、Text、LineChart
- [一周睡眠](../examples/sleep.json) · Column、Text、BarChart、Row、Stat
- [三天行程](../examples/itinerary.json) · Column、Fields、Tabs、Steps
- [套餐比较](../examples/compare.json) · Column、Text、Table、Choice、Button
- [团建报名](../examples/signup.json) · Column、Text、Row、TextField、NumberField、DateField、Select、Choice、Switch、Button
