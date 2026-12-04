# Changelog — Melvor2-MCP

## Unreleased — Linux 支持

- 新增 Steam 原生 Linux 版支持：`Setup.sh`、`bridge/InstallBridge.sh`/`UninstallBridge.sh`、`StartDashboard.sh`、`bridge/linux/`（原生 libhostfxr 包装器）。
- `melvor2_mcp/paths.py` 统一数据目录与游戏进程检测；存档解压在非 Windows 使用纯 Python brotli；`extract_offline.py` 支持 ELF 内嵌 PCK 与 Linux Steam 探测。
- 桥接 `DataFolder` 在 Linux 对齐 Godot `user://`（XDG_DATA_HOME），支持 `MELVOR2_DATA_DIR`。

## V0.0.4-0118a (2026-12-02)

> **MCP 插件版本**：`V0.0.4`（共 28 个 MCP 工具）  
> **适配游戏版本**：`Melvor Idle 2 v0.11.8-alpha`（`0118a`，Godot 4.7.2 / `SaveVersion 33`）  
> **内置桥接版本**：`Melvor2BridgeHook v2.4.0`

### 核心更新内容
- **同步 `0.11.8alpha` 游戏更新与 `SaveVersion 33`**：
  - 离线知识库全量同步至 `v0.11.8-alpha`：支持生火燃烧 `BlessedCore` / `BlessedIronCore`（需 Firemaking + Smithing Lv.72/82，产出 Molten Glass + Prayer Points）、`generate.py` 新增工匠/生火 `CurrencyReward` 展示、新增 `skills/hunting.md` 29 种狩猎陷阱完整对照表、同步更新的专精任务（`AttackTask162`、`ThievingTask171`、Beastcrafting/Cooking 任务调整）、早期战斗掉落率与升级消耗调整。
  - 核验 `AstrologyActionComponent` `SaveVersion 33` 新增 `_showConstellationMiniMap` 位于序列化流尾部，保持离线占星存档解码完全兼容。
- **增强 Ranching 牧场围栏与牧地支持**：
  - 新增 `ranching_buy_land`、`ranching_buy_enclosure`（同系列高阶围栏自动调用 `UpgradeTo` 无损升级；支持 `auto_buy_land` / `replace` 防误删保护）、`ranching_upgrade_enclosure`（省略 `enclosure` 自动升至 `NextEnclosure`）、`ranching_remove_enclosure`、`ranching_buy_enclosure_upgrade`（购买 `AshenEnclosureSupport` 等围栏升级）、`ranching_sell_animal`、`ranching_toggle_autobuy`，并增强 `ranching_buy_animal`（支持 `quantity` 与详尽报错）。
  - 修复 `StateQueries.BuildPassive` 原先误读 `FirstEnclosure` 而非 `CurrentEnclosure` 的问题，补全 `can_purchase`、动物状态、围栏升级与维护度输出。
- **增强 Hunting 狩猎陷阱与诱饵支持**：
  - 新增 `hunting_select_trap`（选择陷阱、`trapless`、`auto_swap`；若原启用了 Trapless 自动先 `DisableTrapless()` 再设陷）、`hunting_toggle_bait`、`hunting_toggle_trapless`。
  - `start_action` 启动狩猎支持直接传入 `trap` / `trapless` / `use_bait` / `auto_swap`，修复重复启动同猎物误 toggle 问题并提供缺陷阱诊断；`list_available_actions('Hunting')` 输出每个猎物的 `compatible_traps`（含仓库数量）与当前陷阱/诱饵状态。
- **环境与兼容自检增强**：
  - `CompatibilityGuard` 新增 Ranching 购地/围栏/升级与 Hunting 设陷/诱饵/无陷阱的反射自检；`save_io.py` 与 `InstallBridge.ps1` 自动探测 `%USERPROFILE%\.dotnet` 作为 `DOTNET_ROOT` / `dotnet` CLI。

---

## V0.0.3-0117a (2026-11-29)

> **MCP 插件版本**：`V0.0.3`（共 28 个 MCP 工具）  
> **适配游戏版本**：`Melvor Idle 2 v0.11.7-alpha`（`0117a`，Godot 4.7.2 / `SaveVersion 32`）  
> **内置桥接版本**：`Melvor2BridgeHook v2.3.0`

### 核心更新内容
- **灵巧死亡风险保护与主动智能自动进食（Proactive Auto-Eat）**：
  - **离线静态校验**：`plan_validator.py` 新增灵巧（Agility）赛道 Max Hit 死亡风险校验，结合玩家当前最大生命值与自带 Auto-Eat 阈值拦截致命赛道配置。
  - **游戏内实时护卫（`PlanScheduler v2.3.0`）**：启动赛道前自动执行实时 Max Hit 安全拦截与预补血；订阅 `Combat.Player.GlobalHealth.SelfCurrentChanged` 在每次扣血当帧即时调用 `ManualEat()` 维持血线高于 Max Hit，缺粮或补血失败时立刻安全停步并暂停计划。
- **修复专精任务解析（Issue #1）**：
  - `knowledge/generate.py`、`plan_validator.py` 与 `server.py` 完整解析全部 **35 类**专精任务目标、**7 类 `Conditions`**（战斗等级区间、敌我流派/架势、屠魔任务、激活祷告消耗、护甲/护盾）及 `ConditionGoal`/`TriggerGoal`，消除 `target` 为空与描述断层，实时/离线 `get_mastery_tasks` 均输出结构化条件字段。
- **补齐占星与全量知识库模块 + SaveVersion 32 离线存档修复**：
  - 新增 `get_astrology` MCP 工具（总计 28 个工具）与桥接 `GET /astrology` 接口；新增 `knowledge/data/astrology_index.json`（12 星座 240 节点 ID 与知识阈值）与 `knowledge/data/agility_index.json`（370 障碍 Max Hit 与捷径）。
  - 离线存档解析器（`save_parser.py`）新增 `Astrology`、`Statistics`、`Combat.Player` 解码，并修复 `SaveVersion 32` 银行标签图标导致的离线仓库解析失败问题。
  - 全面补全知识库文档：`skills/astrology.md`、`skills/agility.md`、战斗附魔/被动/三角与元素克制、农耕地块、牧场土地/围栏/升级、狩猎区域与稀有物种、偷窃掉落表与干扰装置、铁砧/星界供奉模式，以及按技能分组的 175 个 `ToolbeltSlot` ID；顺带修复 `GameOperations.AutoDetectToolbeltSlot`（`FitsInSlot`/`FitsType`）。

---

## V0.0.2-0117a (2026-11-25)

> **MCP 插件版本**：`V0.0.2`  
> **适配游戏版本**：`Melvor Idle 2 v0.11.7-alpha`（`0117a`，Godot 4.7.2 / SaveVersion `Alpha0_11_5_5`）  
> **内置桥接版本**：`Melvor2BridgeHook v2.2.0`

### 核心更新内容
- **同步 `0.11.7alpha` 游戏版本数据**：
  - 离线知识库全量同步至 `0.11.7alpha`（涵盖深渊锭/深渊钥匙 XP 调整、27 种农耕自动化消耗下调、烹饪 Rank3 +30 熟练度实装、8 种基础狩猎陷阱保底加成、敏捷奖章商店 11 子类细分与献祭砧规则更新等）。
- **新增技能专精公会（Mastery Guild）全链路支持**：
  - **知识库**：新增 `knowledge/mastery.md` 与 `knowledge/data/mastery_index.json`（覆盖全 25 技能共 **3,251 个专精任务**与 **150 项段位加成**，以及 42 套装备套装与图鉴/劫案信息）。
  - **离线解析与 MCP 工具**：`save_parser.py` 新增专精公会进度、宠物（Pets）、篝火（Bonfire）与敏捷技巧（Techniques）离线解析；MCP 扩展至 **27 个工具**，新增 `get_mastery_tasks` 查询各技能专精任务进度与推荐任务。
  - **游戏内桥接（`v2.2.0`）**：新增 `GET /mastery` 接口、`/state` 专精摘要字段，并将 `MasteryGuild` 纳入 `CompatibilityGuard` 7 大子系统反射自检。
- **六大维度规划框架升级**：
  - `knowledge/planning.md` 升级为六大维度规划规范（主/支线任务、技能专精公会、工具带/装备套装、永久加成、被动技能、战斗生态）。
- **可视化面板全面改版（`dashboard/index.html`）**：
  - 全新设计「羊皮手账 / 暗墨黄铜」双主题编辑排版界面，集成专精段位视图与 EA 兼容诊断矩阵（同步内嵌于 `Melvor2BridgeHook.dll` 及独立面板 `dashboard.py`）。

---

## V0.0.1-0116a1 (2026-11-24)

> **MCP 插件版本**：`V0.0.1`  
> **适配游戏版本**：`Melvor Idle 2 v0.11.6-alpha.1`（`0116a1`，Godot 4.7.2 / SaveVersion `Alpha0_11_5_5`）  
> **内置桥接版本**：`Melvor2BridgeHook v2.1.0`

### 首个公开测试版本核心内容
- **全离线知识库提取引擎（`knowledge/extract_offline.py` + `generate.py`）**：直接从 `Melvor2.exe` 内嵌 Godot 4 PCK 提取 `MelvorBase.json` 与中英文语言包，自动生成 1,811 物品、37 任务、499 商店、192 敌人掉落、25 技能配方与 519 条跨系统流转文档。
- **离线二进制存档全量解析（`save_parser.py` + `SaveDecompress.exe`）**：支持离线解析技能/XP、银行仓库、货币、主/支线任务进度、商店购买、装备、工具带、食物、战斗配置与屠魔任务。
- **游戏内自主计划队列调度器（`PlanScheduler`）**：支持 8 种条件切换、离线提交与断点续跑、手动操作礼让与低食物自动停战守卫。
- **全覆盖实时操控桥接（`Melvor2BridgeHook.dll` + `hostfxr_wrapper.dll`）**：纯反射零编译依赖，覆盖 30+ 项操作与 `CompatibilityGuard` 异常熔断保护。
- **双模式可视化面板与一键便携部署脚本**：提供 `Setup.ps1`、`InstallBridge.ps1`、`UninstallBridge.ps1` 与 `StartDashboard.ps1`。
