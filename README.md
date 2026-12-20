# Project Hero

《时沙编年史：凡人诗篇》的 Unity 战术战斗原型。战斗以连续整数时间轴、三角网格、固定行动窗口与肾上腺素为核心，采用纯 C# 逻辑和 Unity 表现分层。

## 从这里开始

- [游戏设计文档](设计文档/游戏设计文档.md)：当前玩法、范围、界面目标与旧规则处理。
- [文档导航](设计文档/README.md)：概念、HUD、历史稿和维护记录。
- [架构优化方案](优化任务/方案/优化方案-逻辑表现解耦与逻辑帧判定.md)：冻结规则、公式与架构契约。
- [实施任务导航](优化任务/README.md)：任务包、最新收尾状态与原始证据入口。
- [优化任务目录整理记录](设计文档/维护/优化任务目录整理记录-2026-10-26.md)：当前目录职责、方案与测试结果的迁移映射；[此前项目整理](设计文档/维护/项目结构与整理记录-2026-10-13.md)保留追溯。

## 打开项目

在 Unity Hub 中添加当前仓库根目录，使用 [ProjectVersion.txt](ProjectSettings/ProjectVersion.txt) 指定的 **6000.6.2f1**。生产战斗入口为 [CombatSampleScene](Assets/Scenes/CombatSampleScene.unity)。依赖配置位于 Packages；不要按旧 README 的 Unity 2022.3 建议打开。

本机项目目录已合并为 `C:\Users\1\repos\Project Hero`，`Assets/`、`Packages/`、`ProjectSettings/` 与 `.git/` 直接位于此目录。Unity Hub、Codex 或 IDE 中的本地项目入口应选择该位置；原 `Project Hero\Project-Hero` 路径按[目录合并记录](设计文档/维护/项目根目录合并记录-2026-10-26.md)追溯。

## 目录

| 路径 | 内容 |
|---|---|
| 设计文档/ | 当前设计、概念叙事、界面契约、历史与维护说明 |
| 优化任务/ | 优化工作统一入口：方案/ 存放规则与迁移方案，编号任务包定义施工步骤，执行记录/ 保存交接、验证工具与证据 |
| Assets/Scripts/Logic/ | 纯 C# 战斗内核，程序集禁止 UnityEngine 引用 |
| Assets/Scripts/Authoring/、UnityAuthoring/ | 编辑配置、兼容导入与场景配置接入 |
| Assets/Scripts/UnityView/ | 唯一时钟驱动、输入投递、表现投影与开发者回放 |
| Assets/Scripts/Grid/ | 原有共享网格类型；权威逻辑网格位于 Logic/Grid/ |
| Assets/Scripts/Editor/、Core/、Demos/、UI/、Visuals/ | 编辑器工具及保留的旧诊断代码，按源码编译边界使用 |
| Assets/Materials/ | 项目材质，原 Material/ 已合并至此 |
| Assets/Prefab/ | 原型 Prefab；现有诊断工具使用此稳定路径 |
| Assets/Scenes/、Diagnostics/Editor/ | 生产场景与编辑器旧系统对照场景 |
| Assets/Tests/ | EditMode / PlayMode 验证，读取各自程序集定义 |
| Assets/Input/ | 输入动作资产及其生成的 C# 封装 |
| Assets/Resources/ActionLibrary/、GeneratedActions/ | 动作库与攻击范围资产 |
| Assets/Resources/Unit Volume/ | 单位共享的逻辑体积，由配置引用 |
| Assets/Resources/BattleUnits/ | 作战单位与环境单位的配置 |
| Assets/Resources/BattleWeapons/ | 主手武器、成长属性与招式清单 |
| Assets/Resources/UISprite/ | 界面图标 |
| Assets/Settings/、Assets/TextMesh Pro/ | 渲染设置与第三方文字资源 |
| Packages/、ProjectSettings/ | Unity 包依赖和项目设置 |

Library、Logs、UserSettings 等为本地生成目录，沿用现有忽略规则，不手动移动或提交。

## 当前状态

截至 **2026-12-12**，主场景运行 v13 先攻规则，沿用标量冲击和 v0.5 小数值，默认双方均为 24 生命、10 抗冲击。战前可选择长枪或战锤，并可将一次试玩升级投入主属性或先攻。[战前与单位配置](设计文档/工具/体积与技能范围编辑器.md)

主场景默认 **6 对 6**，我方六人由玩家操作，敌方六人由 AI 控制。开局有两个敌我混编组、两个同阵营组。两段石墙与四只木箱占据移动空间，分组只读锚点距离。战前配装与试玩加点作用于主角，首个窗口由我方先锋获得。[玩法与示例](设计文档/游戏设计文档.md#先攻) · [十二单位原型结果](优化任务/执行记录/十二单位先攻分组-2026-12-07/README.md)

现有 HUD M1～M4 已完成实操与 Windows Player 补验，卡片对抗属于后续界面设计。正式性能、分配与 GC 验收及全量 PlayMode 仍待完成。[HUD 补验](优化任务/执行记录/M2-M4-补验完成-2026-10-17.md) · [新版卡片](设计文档/界面/战斗HUD-单位卡与行动时序.md) · [任务 26](优化任务/26-标量冲击与控制时序.md)
