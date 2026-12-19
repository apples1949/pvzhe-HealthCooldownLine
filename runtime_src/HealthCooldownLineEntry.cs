using System;
using System.Reflection;
using Godot;
using PVZHE.ModEditor.ModSystem;

/// <summary>
/// 「血量显示新增一行：角色计时器倒计时」的托管运行时入口。
///
/// 需求：在原有血条（护盾 / 头盔 / 本体 三行）下方**再加一行**，
///       显示**该角色当前武器的装填剩余时间**（加农炮 <c>CannonComponent.restTime</c>）；
///       **只在有加农炮组件的角色上出现**（全库 10 个），且只在真的在装填时显示。
///
/// ── 为什么必须写 C# ─────────────────────────────────────────────
/// 这一行要**每帧读运行时状态**再写进 Label。数据侧（.tres/.tscn）只能定义静态字段，
/// 没有任何「把 A 组件的运行时数值写进 B 组件 UI」的机制，所以纯资源做不到。
///
/// ── 实读到的引擎事实（都来自 PlantsVsZombies.dll 元数据 + 解包数据，不是猜的）──
///   · 加农炮的「装填时间」是 <c>CannonComponent.restTime</c>（首次是 firstRestTime），
///     配置在共享定义 <c>Script/Component/TowerDefense/Character/CannonComponent/Definitions/
///     CobCannonDefinition.tres</c>（实测 restTime = 35.0）；
///     <b>运行时的剩余量在 private 字段 <c>_restTimerRemaining</c></b>，另有
///     <c>_restTimerRunning</c> / <c>_restTimerPaused</c> / <c>_pausedRestTimerRemaining</c>。
///     组件 InstanceId = "character.cannon"。
///   · 用该组件的角色共 10 个：CobCannon(玉米加农炮)、PeaCannon、IceCobCannon、DoomCobCannon、
///     GarCobCannon、PotatoCobCannon、PumpkinCannon、PowShroom、MagnetShroomDM、
///     ZombieNormalCobCannon。
///
/// ── 铁律（技能文档 §1）─────────────────────────────────────────
/// Initialize / OnAllModsLoaded / Shutdown **一律不许抛**：
/// TryInitializeRuntimeEntry 失败 → 整包无条件回滚（不受 runtimeAssemblyPolicy 保护）；
/// NotifyAllModsLoaded 失败 → State = Failed。所以三个回调全部 try/catch 吞异常。
///
/// ── 反射为什么用在这里 ────────────────────────────────────────
/// 字段类型（timerWaitTime 是 float 还是 double、bodyHitpointLabel 是不是 Label）
/// 没有从元数据里逐个确认过，用强类型访问一旦猜错就是编译期硬失败；
/// 用反射取字段值 + Convert.ToDouble，编译期零假设，运行时最多退化成「不显示」。
/// 技能文档 §6 也提醒：反射接缝要单独加闸门（见 check_gates.cs）。
/// </summary>
/// ★ v1.26.0：改为 **partial** —— 僵尸专属附加行拆到 ZombieCdA.cs（A 批 16 个僵尸）/
///   ZombieCdB.cs（B 批 15 个僵尸），由 zombie-dev-a / zombie-dev-b 分别维护，
///   三者是**同一个类**的不同部分（同一程序集），因此本文件里所有 private 成员
///   （AddLine / AddTimer / CatOn / ReadyColor / MaxTotalLines / FindFieldAlong …）
///   在另两个文件里**直接可用**，不需要也不会允许重复定义。
public sealed partial class HealthCooldownLineEntry : IXWModRuntimeEntry
{
	// 赞助码注入器（SponsorQrInjector.cs 共享组件）用的包根缓存
	internal static string SponsorQrRoot = null;

	private const string LogPrefix = "[HealthCooldownLine] ";

	/// <summary>CannonComponent（加农炮）在 ComponentSet 里的 InstanceId。</summary>
	private const string CannonInstanceId = "character.cannon";

	/// <summary>自建行 Label 的节点名前缀（v1.7.0：每行一个 Label：ModCooldownOwnLine0..5）。</summary>
	private const string OwnLineNamePrefix = "ModCooldownOwnLine";

	/// <summary>单行高度（px）——各行的垂直排布步进。</summary>
	private const float LineHeight = 20f;

	// ---- 各数据源的 InstanceId（全部从对应 Definition.tres 实读确认）----
	private const string PotatoInstanceId = "character.potato";
	private const string BowlingInstanceId = "character.bowling";
	private const string CatapultInstanceId = "character.catapult";
	private const string TimerInstanceId = "character.timer";
	/// <summary>ChomperComponent（大嘴花咀嚼）的 InstanceId——8 个大嘴花系定义全部为它。</summary>
	private const string ChomperInstanceId = "character.chomper";
	/// <summary>GrowUpComponent（长大）的 InstanceId——9 个角色（阳光菇系/阳光豆/VIP坚果/小鬼僵尸…）。</summary>
	private const string GrowUpInstanceId = "character.grow_up";
	/// <summary>PeriodicAreaEventComponent（周期区域事件）的 InstanceId——冰坚果、伞火把。</summary>
	private const string PeriodicInstanceId = "character.periodic_area_event";
	/// <summary>MagnetComponent（磁力消化）的 InstanceId——9 个磁力系角色（含道具）。</summary>
	private const string MagnetInstanceId = "character.magnet";
	/// <summary>ProduceComponent（阳光/金币/卡包产出）的 InstanceId——29 个产出定义共用。</summary>
	private const string ProduceInstanceId = "character.produce";
	/// <summary>TanglekelpComponent（缠绕海草抓取）的 InstanceId——海草系 6 个角色。</summary>
	private const string TanglekelpInstanceId = "character.tanglekelp";
	/// <summary>GravebusterComponent（墓碑破坏者吞噬墓碑）的 InstanceId。</summary>
	private const string GravebusterInstanceId = "character.gravebuster";

	/// <summary>计时器多行显示的上限（防一个角色刷一屏）。</summary>
	private const int MaxTimerLines = 3;
	/// <summary>该角色面板的总行数上限（6 行 ≈ Label 高度 140px 的容量）。</summary>
	private const int MaxTotalLines = 6;

	/// <summary>扫描节流：每 N 帧扫一次全树。血条本身也是节流刷新的，没必要每帧扫。</summary>
	private const int ScanStride = 10;

	// ---- 设置页开关（运行时注入，不覆盖任何游戏资源）----
	/// <summary>BattleOption 对话框根节点名（Prefab/GUI/DialogBox/BattleOption/BattleOption.tscn）。</summary>
	private const string OptionRootName = "BattleOption";
	/// <summary>注入的 CheckBox 节点名（幂等判断用）。</summary>
	private const string OptionCheckBoxName = "ModCooldownCheckBox";
		// ★ 2026-10-13：modifyOptionPanel 设置已删除（用户要求：CD 开关直接由设置页按钮控制）
		private const string KModifyPanel = "modifyOptionPanel";   // 保留常量避免旧代码引用报错
		/// <summary>是否往游戏的「战斗选项」界面注入本 Mod 的开关（默认开）。</summary>
		private static bool _modifyOptionPanel = true;
	/// <summary>「只显示 ≥5 秒」CheckBox 的节点名（v1.19.0）。</summary>
	private const string OnlyLongCheckBoxName = "ModOnlyLongCheckBox";
	/// <summary>两列布局的外层水平容器名（幂等判断用）。</summary>
	private const string OptionColumnsName = "ModOptionColumns";
	/// <summary>本 Mod 所在的新列（右列）名。</summary>
	private const string OptionModColumnName = "ModOptionColumn";
	/// <summary>署名/防冒用声明行的节点名。</summary>
	private const string OptionAuthorLabelName = "ModAuthorLabel";
	/// <summary>开关状态持久化文件（Godot user:// = %APPDATA%\Godot\app_userdata\植物大战僵尸杂交版\）。</summary>
	private const string ConfigPath = "user://HealthCooldownLine.cfg";
	/// <summary>
	/// 缠绕海草"抓取 X/Y"显示硬编码关闭（2026-09-27 用户要求：关闭显示、保留代码）。
	/// 需要恢复时把此值改为 true 即可（代码与诊断探针都完整保留）。
	/// </summary>
	private const bool EnableGrabLine = false;
	/// <summary>
	/// 疯狂海草"点击 X.Xs / 可点击"显示硬编码关闭（2026-09-27 用户要求：关闭显示、保留代码）。
	/// </summary>
	private const bool EnableKelpClick = false;
	/// <summary>
	/// 周期区域事件（"触发 X.Xs"）显示硬编码关闭（2026-09-27 用户要求：关闭显示、保留代码）。
	/// </summary>
	private const bool EnablePeriodEvent = false;
	/// <summary>
	/// **双格植物名单**（v1.11.6）——这类植物占两格、角色原点在左格，行标签默认只盖第一格；
	/// 名单内的植物显示**向右偏移半格**以"居中到两格中间"。
	/// 卡牌特性栏标注"双格"的族群：**全部加农炮变体**（CobCannon/IceCobCannon 寒冰加农炮/
	/// DoomCobCannon 毁灭加农炮/GarCobCannon/PotatoCobCannon）+ **HotDog 热狗射手**。
	/// （"CobCannon"片段精确匹配加农炮系、不误伤 PumpkinCannon 等）
	/// </summary>
	private static readonly string[] DoubleWidthPlants = { "CobCannon", "HotDog" };
	/// <summary>双格植物的水平居中偏移（半格宽，像素；实测可调）。</summary>
	private const float DoubleWidthShift = 50f;

	/// <summary>是否双格植物（名单片段匹配）。</summary>
	private static bool IsDoubleWidth(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return false;
		}
		for (int i = 0; i < DoubleWidthPlants.Length; i++)
		{
			if (name.Contains(DoubleWidthPlants[i]))
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// 是否"障碍物/物件"类角色（v1.13.0）——坑洞（Crater 系）、墓碑（Gravestone 系，含
	/// TimeBomb/TimeNuke）、大火（ItemMegaFire）。它们的计时归"障碍物消失"开关，
	/// 并额外显示血量（"障碍物血量"开关）。
	/// </summary>
	private static bool IsObstacleCharacter(TowerDefenseCharacter ch)
	{
		try
		{
			string n = ch.GetType().Name;
			return n.Contains("Crater") || n.Contains("GraveStone") || n.Contains("Gravestone")
				|| n.Contains("TimeBomb") || n.Contains("TimeNuke") || n.Contains("MegaFire");
		}
		catch { return false; }
	}

	/// <summary>
	/// **广义障碍物**（v1.13.9）：非植物 / 非僵尸 / 非割草机，且**身上有 HurtComponent（有血量）**
	/// 的角色都算——覆盖垃圾桶（TrashBin）等名单外的障碍物。血量显示用此判定；
	/// "障碍物消失"计时分流仍用 `IsObstacleCharacter`（5 类精确名单）。
	/// ★ v1.23.0 起本判定改为**实例方法**（要写诊断日志 `_obstacleHpReported` / `Info`），
	///   唯一调用点 `TryCollectObstacleHp` 本来就是实例方法。
	/// </summary>
	private bool IsObstacleLike(TowerDefenseCharacter ch)
	{
		try
		{
			string tn = ch.GetType().Name;
			if (tn.Contains("Plant") || tn.Contains("Zombie") || tn.Contains("Mower")
				|| tn.Contains("Crater"))
			{
				return false;   // v1.14.0：坑洞也排除（不显示血量）
			}
			// ★★ v1.16.4（用户："障碍物血量会显示普通罐子的血量，不应该显示；
			//   植物罐子和僵尸罐子目前是正常不显示的"）：
			//   罐子系角色类名是 `TowerDefenseVaseNormal` / `TowerDefenseVasePlant` /
			//   `TowerDefenseVaseZombie` / `TowerDefenseVaseSquashBlack`（基类 `TowerDefenseVase`）。
			//   `VasePlant`/`VaseZombie` 因为名字里带 Plant/Zombie 被上面拦下了，
			//   **`VaseNormal`（普通罐子）名字里两样都没有** ⇒ 漏网，把罐子的"血量"也显示了。
			//   ⇒ 统一按 `Vase` 排除（罐子是"容器"，不是有血量的障碍物）。
			if (tn.Contains("Vase"))
			{
				return false;
			}
			// ★★ v1.23.0（用户："障碍物血量显示了雪球的血量，不应该显示"）：
			//   雪球 = 「雪球射手」`TowerDefensePlantSnowManPea` 生成的**可滚动物件**
			//   `TowerDefenseItemSnowBall`（`Asset/Anime/Character/Item/SnowBall`）：
			//   按一下就开始往一侧滚、撞僵尸（打满 5 次 / 出界 / 入水即消失）——**它是武器，不是障碍物**。
			//   它之所以被"广义障碍物"判定命中，是因为它挂了 `BowlingComponent`（滚球机制）并继承了
			//   通用角色组件集 `Prefab/TowerDefense/Character/ComponentSets/TowerDefenseCharacterComponentSet.tres`
			//   （该组件集**所有角色都有** HurtComponent / ShowHealthComponent）⇒ 类名里既没有 Plant
			//   也没有 Zombie，血量就被当成"障碍物血量"显示出来了。
			//   ⇒ 排除依据取 **`BowlingComponent`（InstanceId = "character.bowling"）**：
			//     全库 15 个挂它的角色里 13 个是坚果系植物（上面 `Contains("Plant")` 已拦），
			//     剩下两个正是**雪球 `ItemSnowBall`** 与同族滚球道具**足球 `ItemSoccerBall`**。
			//   另加类名兜底（`SnowBall` / `SoccerBall`）——万一某个滚球道具的 bowling 组件
			//   还没注册进运行时表（`InitiallyAlive=false` 期间），单靠组件判定会漏，名字兜底必中。
			if (tn.Contains("SnowBall") || tn.Contains("SoccerBall"))
			{
				return false;
			}
			// ★★ v1.27.0（用户："巨型雪球 / 巨型冰球 / 烈焰毒物 也不该显示血量"）：
			//   真身全在 `unpack\Asset\Anime\Character\Item\` 下，是**召唤物/投射物**，不是障碍物：
			//     · 巨型雪球 = `TowerDefenseItemSnowBall`（雪球射手滚出的球，v1.23.0 已按名字排除）
			//     · 巨型冰球 = `TowerDefenseItemIceball`
			//     · 烈焰毒物 = `TowerDefenseItemPoisonMist`
			//     · 巨型火球 = `TowerDefenseItemFireball`
			//   ⇒ **判据一（主判据）：类名族前缀 `TowerDefenseItem`** —— `Item\` 目录下 17 个脚本里
			//     16 个都是这个前缀（唯一例外 `TowerDefenseReverseRake` 是割草机类，命中
			//     `TowerDefenseGravestone` 之外的名单，不受影响）。用"族前缀"而不是逐个类名，
			//     以后新增任何 `Item` 类道具自动被排除，不用再补名单。
			//   ⇒ 判据二：几个不带 `Item` 前缀的移动特效类名兜底。
			//   ⚠️ 为什么**不用组件判据**（zombie-dev-a 2026-11-08 复核指出，原写法是死代码）：
			//     冰球/火球挂的是 **`GroundMoveComponent`**（`Script\Component\TowerDefense\Character\
			//     GroundMoveComponent\GroundMoveComponent.cs:4`），而 `MoveComponent` 是**另一套旧组件**
			//     （`Script\Component\MoveComponent\MoveComponent.cs:5`，属于 `ComponentBase` 体系），
			//     两者**无继承关系** ⇒ `FindComponentOfType<MoveComponent>` 对它们恒为 null。
			//     也不能改判 `GroundMoveComponent`：**所有僵尸**的组件集都挂了它
			//     （`Prefab\...\ComponentSets\TowerDefenseZombieComponentSet.tres:4`），只是本方法开头
			//     `tn.Contains("Zombie")` 先拦住了 —— 那是隐式顺序耦合，改动极易炸。
			if (tn.StartsWith("TowerDefenseItem", StringComparison.Ordinal))
			{
				if (_obstacleHpReported.Add("ITEM|" + tn))
				{
					Info("血量跳过[" + tn + "]：Item 系召唤物/投射物，不是障碍物");
				}
				return false;
			}
			if (tn.Contains("Iceball") || tn.Contains("IceBall") || tn.Contains("Fireball")
				|| tn.Contains("PoisonMist") || tn.Contains("SurfWave") || tn.Contains("Spikeball")
				|| tn.Contains("Brain"))
			{
				return false;
			}
			ComponentManager cmL = ch.componentManager;
			if (cmL == null)
			{
				return false;
			}
			if (FindComponentOfType<BowlingComponent>(cmL) != null)
			{
				if (_obstacleHpReported.Add("BOWL|" + tn))
				{
					Info("血量跳过[" + tn + "]：滚球类道具（有 BowlingComponent），不是障碍物");
				}
				return false;
			}
			return FindComponentOfType<HurtComponent>(cmL) != null;
		}
		catch { return false; }
	}

	/// <summary>
	/// ★ v1.15.8：**Godot Timer 型"消失倒计时"**——某些限时物件（如蜘蛛网
	/// `TowerDefenseBungiTargetSP`，源码：`public double lifetime = 15.0;` + 一个
	/// `Timer{WaitTime=lifetime}` 子节点，超时即自己消失）**不走 `CharacterTimerComponent`**，
	/// 所以原来的计时器分支读不到。这里直接找角色节点下的 **Godot `Timer` 子节点**，
	/// 读其 **`TimeLeft`（剩余秒）/`WaitTime`（总时长）**。
	/// 归"障碍物消失"开关（CatOn(1)）；仅对"障碍物类"生效，避免误报。
	/// </summary>
	private void TryCollectGodotTimerLine(TowerDefenseCharacter character,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		try
		{
			// ★ v1.16.0：Timer 归属与标签的精细处理（用户要求）：
			//   ① **僵尸身上的 Timer 不显示**——实测那类是"外来特效计时"（大蒜鸟 GarlicBird 把
			//      5s 特效 Timer `AddChild` 到僵尸身上），不是僵尸自己的机制；全库无僵尸类自建 Timer，
			//      所以"僵尸节点上的 Timer"一律跳过是安全的；
			//   ② **南瓜灯 PumpLantern** 的 Timer 语义是"每 50 秒生成一次护盾"⇒ 标签用 **"护盾"**；
			//      其余角色用中性"计时"（蜘蛛网=存在时长等）。
			string cn16 = SafeCharName(character) ?? "";
			if (cn16.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return;   // 僵尸身上的 Timer 不显示
			}
			Godot.Timer tmr = null;
			int n = character.GetChildCount();
			for (int i = 0; i < n; i++)
			{
				Node c = character.GetChild(i, false);
				if (c is Godot.Timer t2 && GodotObject.IsInstanceValid(t2))
				{
					tmr = t2;
					break;
				}
			}
			if (tmr == null)
			{
				return;
			}
			double left = tmr.TimeLeft;
			double wait = tmr.WaitTime;
			if (_obstacleHpReported.Add("TMR|" + cn16 + "|" + wait.ToString("0.###")))
			{
				Info("计时节点[" + cn16 + "]：Timer WaitTime="
					+ wait.ToString("0.###") + " TimeLeft=" + left.ToString("0.###"));
			}
			if (CatOn(1) && left > 0.0 && lines.Count < MaxTotalLines)
			{
				string tag16 = "计时";
				if (cn16.IndexOf("PumpLantern", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					tag16 = "护盾";
				}
				AddTimer(lines, tag16 + " " + left.ToString("0.0") + "s", BusyColor, wait);
			}
		}
		catch { }
	}

	/// <summary>
	/// 障碍物血量（v1.13.0）：读游戏血条组件 `ShowHealthComponent._bodyDisplayText`
	/// （游戏当前显示的本体血量文本，如 "1500/1500"）→ 显示"血量 X"。
	/// </summary>
	private void TryCollectObstacleHp(TowerDefenseCharacter character, string charName,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		try
		{
			// v1.14.0：**坑洞（Crater 系）不显示血量**（用户要求——坑洞没有"血量"概念，
			//   其"消失"计时仍由"障碍物消失"开关正常显示）。
			string tn0 = character.GetType().Name;
			if (tn0.Contains("Crater"))
			{
				return;
			}
			// ★★ v1.27.0（zombie-dev-a 2026-11-08 复核指出，含 Lead 要求的"核实同类"）：
			//   **烈焰 `TowerDefenseItemMegaFire` 必须在这里单独拦**——
			//   它命中 `IsObstacleCharacter()` 的 `Contains("MegaFire")` 分支 ⇒ 该闸门是
			//   `!IsObstacleCharacter && !IsObstacleLike`（任一为真就放行）⇒ 它会**绕过
			//   `IsObstacleLike` 里的整个排除表**，仍去显示"血量"。
			//   图鉴定性：烈焰 = 物品（召唤物），韧性 `---`（无血量），**不收血**；
			//   但它的 **15 秒 AutoDestroy「消失」计时必须保留**（走通用通道 ②，
			//   `Item\MegaFire\Scene\TowerDefenseItemMegaFireTimerComponentDefinition.tres:8`
			//   `"AutoDestroy": 15.0`，`TimerLabel` 已映射为「消失」）——所以只拦"血量"，
			//   不动那条计时通道。
			//   ⚠️ **不能**笼统改 `IsObstacleCharacter` 的 `MegaFire` 分支：`TimeBomb`(3000) /
			//   `TimeNuke`(6000) 的 config 有**真实 hitpoints**，必须继续显示血量。
			//   同类核实：`Item\` 下带 `Mega` 前缀的只有 `ItemMegaFire` 一个
			//   （`Asset\Anime\Character\Item\MegaFire\Scene\TowerDefenseItemMegaFire.cs`），
			//   其余 Item 系已由 `IsObstacleLike` 的 `TowerDefenseItem` 族前缀拦下。
			if (tn0.Contains("MegaFire"))
			{
				if (_obstacleHpReported.Add("MEGAFIRE|" + tn0))
				{
					Info("血量跳过[" + tn0 + "]：烈焰是召唤物/物品（图鉴韧性 ---），不是有血量的障碍物");
				}
				return;
			}
			if (!IsObstacleCharacter(character) && !IsObstacleLike(character))
			{
				return;
			}
			// ★ v1.16.1：**护盾类障碍物不再显示血量**——游戏原生血条已经显示它们
			//   （用户要求"护盾障碍物就不用显示血量了，游戏本来就有显示"）。
			//   名单（类名片段）：`Sheild`/`Shield`（`TargetSheild`、`Item/Sheild`）。
			// ★ v1.16.2：**符石类（RuneStone）从本名单移除**——用户明确"符石类要显示血量"，
			//   符石不是护盾，游戏也不会给它画原生血条，必须照常输出 `血量 X/Y`。
			try
			{
				string tn17 = character.GetType().Name;
				if (tn17.IndexOf("Sheild", StringComparison.OrdinalIgnoreCase) >= 0
					|| tn17.IndexOf("Shield", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					if (_obstacleHpReported.Add("SHLD|" + (charName ?? "?")))
					{
						Info("血量跳过[" + (charName ?? "?") + "]：护盾类（游戏自带血条，不重复显示）");
					}
					return;
				}
			}
			catch { }
			ComponentManager cmH = character.componentManager;
			if (cmH == null)
			{
				return;
			}
			// ★★ v1.14.3：**能挡子弹 = 挂了 BlockComponent**（由新解包的 C# 源码**定案**）：
			//   `Script/Component/TowerDefense/Character/BlockComponent/BlockComponent.cs`：
			//   `public sealed class BlockComponent : CharacterComponentRuntime,
			//    IProjectileZoneBinding, IProjectileZone, ICatapultProjectileBlockZone`
			//   —— 它才是"子弹是否被挡住"的权威实现（字段：`blockType`/`extendGrid`/`checkShape`/
			//   `checkLadder`/`reboundProjectile`/`WorldRect`/`RowSpan`）。
			//   ⇒ 没有 BlockComponent 的障碍物**不挡子弹** → 不显示血量。
			//   （v1.14.2 用的"命中盒字段"判据已被替换——那是间接信号，这是权威判据。）
			// ★★ v1.15.5："能被攻击"判据升级为**目标系统口径**（源码 `TargetSystem.cs` 693 行——
			//   投射物选目标的完整条件）：
			//     instance.canBeCollection && !instance.invincible && !instance.hologram
			//     && targetRegistrationComponent.canProjectileCheck
			//   叠加原有的"命中盒有效"（`_hitBoxAvailable && _hitBoxDefaultEnabled` 且未抑制）。
			//   实测背景：**普通墓碑**（无命中盒 + 抑制=4）已拦下；**科技地砖 FloorQX**
			//   （hitBoxAvail=True）仍显示 ⇒ 需要 instance 层标志（无敌/幻象/可选中）才能覆盖它。
			//   安全兜底：字段取不到一律**放行**。诊断打印**全部原始值**，便于按实测校准。
			try
			{
				FieldInfo fa16 = FindFieldAlong(character.GetType(), "_hitBoxAvailable");
				FieldInfo fe16 = FindFieldAlong(character.GetType(), "_hitBoxDefaultEnabled");
				FieldInfo fs16 = FindFieldAlong(character.GetType(), "_hitBoxSuppression");
				bool hbOk = true;
				string dbgHb = "";
				if (fa16 != null && fe16 != null)
				{
					bool a16 = (fa16.GetValue(character) is bool b16a) && b16a;
					bool e16 = (fe16.GetValue(character) is bool b16e) && b16e;
					int s16 = (fs16 != null && fs16.GetValue(character) != null)
						? Convert.ToInt32(fs16.GetValue(character)) : 0;
					hbOk = a16 && e16 && s16 <= 0;
					dbgHb = " hitBox=" + a16 + "/" + e16 + "/" + s16;
				}
				// instance 层（血量真身同一路径：HurtComponent._damageInstance）
				bool instOk = true;
				string dbgInst = "";
				try
				{
					HurtComponent hc16 = FindComponentOfType<HurtComponent>(cmH);
					object inst16 = (hc16 != null)
						? ReadMember(hc16, _fDamageInstance, "_damageInstance") : null;
					if (inst16 != null)
					{
						// 0.35 兼容：canBeCollection/invincible 在 0.34 与 0.35 都是**属性**（hologram 仍是字段）；
						// 旧代码用 GetField 对属性恒 null ⇒ 本段判定从未生效。改为 TryGetMemberValue（先属性后字段）。
						object cbcObj, invObj, holObj;
						bool hasCbc = TryGetMemberValue(inst16, "canBeCollection", out cbcObj);
						bool hasInv = TryGetMemberValue(inst16, "invincible", out invObj);
						bool hasHol = TryGetMemberValue(inst16, "hologram", out holObj);
						if (hasCbc || hasInv || hasHol)
						{
							bool cbc = (cbcObj is bool v1) && v1;
							bool inv = (invObj is bool v2) && v2;
							bool hol = (holObj is bool v3) && v3;
							// ★ v1.15.7：**去掉 `invincible` 条件**——实测"蜘蛛网类"（BungiTargetSP）
							//   `invincible=True` 但仍需要有血量显示（游戏的"无敌"多指"不可被普通攻击
							//   打死"，并不代表"没有血量"）。改为：可选中 && 非幻象。
							//   （普通墓碑靠 hitBox=False 拦、科技地砖靠 canBeCollection=False 拦。）
							instOk = (!hasCbc || cbc) && (!hasHol || !hol);
							dbgInst = " canBeCollection=" + (hasCbc ? cbc.ToString() : "?")
								+ " invincible=" + (hasInv ? inv.ToString() : "?")
								+ "(不参与判定) hologram=" + (hasHol ? hol.ToString() : "?");
						}
					}
				}
				catch { }
				bool attackable = hbOk && instOk;
				if (_obstacleHpReported.Add("HB16|" + (charName ?? "?")))
				{
					Info("可攻击判定[" + (charName ?? "?") + "]：" + dbgHb + dbgInst
						+ " → 可攻击=" + attackable);
				}
				if (!attackable)
				{
					return;   // 不可被攻击 → 不显示血量
				}
			}
			catch { }
			string hpTxt = null;
			string dbgState = "";
			string dbgLabel = "";
			string dbgText = "";
			string dbgHurt = "";
			// ★★ v1.13.8：**血量真身**——`HurtComponent._damageInstance`（TowerDefenseCharacterInstance）
			//   的 `hitpoints`（当前）/ `hitpointsBase`（上限）。**任何时刻可读、与血条显示无关**！
			//   （这是"仔细看炸弹/墓碑"后找到的：HurtComponent 是受伤组件，管线持有角色实例血量的正本。）
			try
			{
				HurtComponent hcH = FindComponentOfType<HurtComponent>(cmH);
				if (hcH != null)
				{
					// 0.35 兼容：_damageInstance 仍是私有字段；若未来改属性 ReadMember 可自动回退。
					object inst = ReadMember(hcH, _fDamageInstance, "_damageInstance");
					if (inst != null)
					{
						// ★ 0.35 关键修复：TowerDefenseCharacterInstance.hitpoints 由 public 字段 → public 属性
						//   （旧 GetField("hitpoints") 在 0.35 恒 null ⇒ 障碍物/墓碑/科技地砖血量全空）。
						//   hutpointsBase 仍是字段但改用 GetMemberValue（属性/字段双兼容）。
						object hpObj = GetMemberValue(inst, "hitpoints");
						object hpMaxObj = GetMemberValue(inst, "hitpointsBase");
						double hp = (hpObj != null) ? Convert.ToDouble(hpObj) : 0.0;
						double hpMax = (hpMaxObj != null) ? Convert.ToDouble(hpMaxObj) : 0.0;
						dbgHurt = " hurt=" + hp.ToString("0") + "/" + hpMax.ToString("0");
						if (hpMax > 0.0)
						{
							hpTxt = hp.ToString("0") + "/" + hpMax.ToString("0");
						}
					}
				}
			}
			catch { }
			ShowHealthComponent shc = FindComponentOfType<ShowHealthComponent>(cmH);
			if (shc == null)
			{
				try { shc = character.showHealthComponent; } catch { }
			}
			if (shc != null)
			{
				// ① 状态结构 `_bodyLabelState`（HealthLabelState：Current/Maximum，Initialized 时才可信）
				try
				{
					if (_fBodyState != null)
					{
						object st = _fBodyState.GetValue(shc);
						if (st != null)
						{
							const System.Reflection.BindingFlags BF = System.Reflection.BindingFlags.Instance
								| System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
							FieldInfo fi0 = st.GetType().GetField("Initialized", BF);
							FieldInfo fc = st.GetType().GetField("Current", BF);
							FieldInfo fm = st.GetType().GetField("Maximum", BF);
							bool init = (fi0 != null) && (fi0.GetValue(st) is bool ib) && ib;
							double cur = (fc != null && fc.GetValue(st) != null)
								? Convert.ToDouble(fc.GetValue(st)) : 0.0;
							double max = (fm != null && fm.GetValue(st) != null)
								? Convert.ToDouble(fm.GetValue(st)) : 0.0;
							dbgState = " state=" + cur.ToString("0") + "/" + max.ToString("0")
								+ " init=" + init;
							if (init && max > 0.0)
							{
								hpTxt = cur.ToString("0") + "/" + max.ToString("0");
							}
						}
					}
				}
				catch { }
				// ② 血条本体 Label 的文本（游戏常显 "HP:x/y"）
				try
				{
					if (_fBodyLabel != null)
					{
						Label lb = _fBodyLabel.GetValue(shc) as Label;
						if (lb != null && GodotObject.IsInstanceValid(lb))
						{
							dbgLabel = " label=\"" + (lb.Text ?? "") + "\"";
							if (string.IsNullOrEmpty(hpTxt) && !string.IsNullOrEmpty(lb.Text))
							{
								hpTxt = lb.Text;
							}
						}
					}
				}
				catch { }
				// ③ 显示缓存文本
				try
				{
					if (_fBodyText != null)
					{
						string tx = _fBodyText.GetValue(shc) as string;
						dbgText = " text=\"" + (tx ?? "") + "\"";
						if (string.IsNullOrEmpty(hpTxt) && !string.IsNullOrEmpty(tx))
						{
							hpTxt = tx;
						}
					}
				}
				catch { }
			}
			// v1.13.7：血量数值平时读不到（血条刷新后才写入）——改为**值出现/变化即记录**，
			//   配合"显示随值出现"：障碍物被攻击/悬停、血条一刷新就能看到"血量 X/Y"。
			if (!string.IsNullOrEmpty(hpTxt))
			{
				if (_obstacleHpReported.Count < 80
					&& _obstacleHpReported.Add((charName ?? "?") + "|" + hpTxt))
				{
					Info("障碍物血量[" + (charName ?? "?") + "]：值=\"" + hpTxt + "\""
						+ dbgHurt + dbgState + dbgLabel);
				}
			}
			else if (_obstacleHpReported.Add("EMPTY|" + (charName ?? "?")))
			{
				Info("障碍物血量[" + (charName ?? "?") + "]：（当前仍空）"
					+ dbgHurt + dbgState + dbgLabel + dbgText);
			}
			if (CatOn(2) && !string.IsNullOrEmpty(hpTxt) && lines.Count < MaxTotalLines)
			{
				AddLine(lines, "血量 " + hpTxt, ReadyColor);
			}
		}
		catch { }
	}
	/// <summary>开关当前状态（默认开，兼容老用户）。</summary>
	/// <summary>一键开关 CD 显示总开关的快捷键（配置面板可改，默认 H）。</summary>
	private const string KToggleHotkey = "toggleHotkey";
						private Callable _hotkeyTick;
	private bool _hotkeyPrev;
	private bool _hotkeyConnected;

	private bool _enabled = true;
	// ---- 6 类功能独立开关（v1.9.0，默认全开；键名见 FeatureKeys）----
	/// <summary>装填与核能（加农炮装填、核弹磁力菇核能充能）。</summary>
	private bool _showLoad = true;
	/// <summary>障碍物消失（坑洞/墓碑/定时炸弹/定时核弹/大火的计时显示）。</summary>
	private bool _showObstacle = true;
	/// <summary>障碍物血量（障碍物的血量文本）。</summary>
	private bool _showObstacleHp = true;
	/// <summary>生成计时（Spawn 键——植物/僵尸版的"生成 X.Xs"）。</summary>
	private bool _showSpawn = true;
	/// <summary>角色计时器其他CD（除障碍物与 Spawn 外的命名计时器）。</summary>
	private bool _showOtherTimer = true;
	/// <summary>成长与充能（长大、蓄能咖啡豆充能）。</summary>
	private bool _showGrowth = true;
	/// <summary>产出倒计时（阳光/金币/卡包）。</summary>
	private bool _showProduce = true;
	/// <summary>战斗辅助（咀嚼、消化、准备、篮球、投石车、啃碑）。</summary>
	private bool _showCombat = true;
	/// <summary>等级与加速（加速/攻速/弹数/伤害/动画/加成 buff）。</summary>
	private bool _showLevel = true;
	/// <summary>
	/// ★ v1.20.0「只显示 ≥5 秒」总过滤 —— **按计时器的总时长判定**（用户 2026-10-06 明确）。
	///
	/// **优先级仅次于总开关**：总开关关闭 ⇒ 一行都不显示；本开关打开 ⇒ 在已通过
	/// 各类开关的行里，再滤掉低于阈值的秒数。UI 上放在第 2 列**总开关的下一行**。
	///
	/// 默认 **false**（不改变老用户现有观感）。配置键见 <see cref="OnlyLongKey"/>。
	/// </summary>
	private bool _onlyLongTimers;

	// ============================================================ v1.26.0「显示僵尸冷却」
	//
	// 用户需求：僵尸血条上也要显示**该僵尸自己的冷却/倒计时**（毁灭菇僵尸爆炸倒计时、
	// 天使僵尸复活间隔与重生后无敌时间、磁场僵尸磁力开启倒计时…）。
	//
	// 为什么单独一个开关，而不是并进既有的 9 类（CatOn(0..8)）：
	//   那 9 类管的是「所有角色都走得通」的通用通道（加农炮/命名计时器/咀嚼/产出…），
	//   类别语义是"这条通道显示什么"；而僵尸 CD 是**逐个僵尸手写**的专属分支
	//   （ZombieCdA.cs 16 个 + ZombieCdB.cs 15 个，共 31 个），用户明确要求能一键关掉，
	//   所以给它一个独立开关 + 独立勾选框。
	//
	/// <summary>
	/// 「显示僵尸冷却」—— 僵尸专属附加行的开关（默认开）。
	///
	/// **优先级**：总开关 <see cref="_enabled"/> &gt; 本开关 &gt; 「只显示 ≥5 秒」过滤。
	///   · `_enabled` = false ⇒ 整个血条 CD 一行都不显示（本开关无意义，代码里根本走不到）；
	///   · 本开关 = false ⇒ **只**不显示僵尸附加行，其他角色（植物/障碍物/加农炮…）照常；
	///   · 本开关 = true ⇒ 僵尸附加行照常显示，并继续受「只显示 ≥5 秒」按总时长过滤。
	/// 实现位置：<see cref="TryCollectZombieCdLines"/>（TryCollectInfo 末尾的唯一调用点）。
	/// </summary>
	private bool _showZombieCd = true;

	// ★ v1.28.0：**僵尸是否显示"加成"行**（默认关）。
	//   背景：v1.27.0 按修 bug 的方向把僵尸的「加速/攻速/伤害/加成 buff」**一刀切不显示**——
	//   因为僵尸的 `FireComponent.timeScale` / `AttackComponent.attackInterval` 是**配置里的设计射速**
	//   （僵尸天生打得更快），当"被加成"呈现会误导（用户报"僵尸豌豆小鬼 加速 100%"）。
	//   用户现要求**可配置**：默认关 = 保持 v1.27.0 行为（僵尸不显示加成，这是正常状态）；
	//   开 = 允许僵尸显示它自己的加速/攻速/伤害/加成行（想看极端玩法/测试时用）。
	//   ⚠️ 图鉴静态行与此无关（静态表里没有加成项）。
	/// <summary>允许僵尸显示「加速/攻速/伤害/加成」行（默认 **false** = 不显示）。</summary>
	private bool _showZombieBoost;

	/// <summary>「僵尸显示加成」的宿主配置键名（与 mod.json 逐字一致）。</summary>
	private const string HostKeyZombieBoost = "showZombieBoost";

	/// <summary>「僵尸显示加成」在 user:// cfg 里的兜底键名。</summary>
	private const string ZombieBoostCfgKey = "feature_zombieboost";

	/// <summary>「僵尸显示加成」勾选框节点名。</summary>
	private const string ZombieBoostCheckBoxName = "ModZombieBoostCheckBox";

	/// <summary>「显示僵尸冷却」在**宿主配置**（mod.json settings）里的键名 —— 必须逐字一致，否则 TrySave 整批拒绝。</summary>
	private const string HostKeyZombieCd = "showZombieCd";

	/// <summary>「显示僵尸冷却」在 **user:// cfg**（兜底/兼容旧用户）里的键名。</summary>
	private const string ZombieCdCfgKey = "feature_zombiecd";

	/// <summary>「显示僵尸冷却」勾选框的节点名（幂等判断 / 状态校准用）。</summary>
	private const string ZombieCdCheckBoxName = "ModZombieCdCheckBox";

	// ============================================================ v1.27.0「图鉴显示冷却」
	//
	// 用户报「图鉴里看不到 CD」。实读源码后的根因（证据见 报告-图鉴CD.md）：
	//   · 图鉴**格子**（`AlmanacZombieWidow`）只 CreateSprite + FreezePreviewTree，**没有任何实体**；
	//   · 图鉴**详情面板**（`InformationPanel.InitPacket`）**会实例化真角色**，但：
	//       `currentCharcter.inGame = false`（InformationPanel.cs:159）、
	//       `SetMainStateMachineDispatchEnabled(false)`（:165）⇒ 战斗循环不跑 ⇒ 所有计时器**永不推进**，
	//       停在初始值 ⇒ 我们原来的"运行时剩余"分支算不出剩余 ⇒ 一片空白；
	//   · 而且面板自带那行「冷却时间」读的是 packet 级 `characterConfig.packetCooldown`
	//       （默认 5.0，僵尸基本不覆盖）⇒ **恒显示一个无意义的 5.0**。
	// ⇒ 正确做法：图鉴/详情面板改用**静态 CD**（读配置里的"满 CD 总时长"），措辞写成"满 CD 10.0s"，
	//   与战斗内的运行时倒计时**分成两条通道**，互不污染。
	//
	/// <summary>
	/// 「图鉴显示冷却」—— 图鉴 / 详情面板里叠加**静态满 CD**（默认开）。
	///
	/// 与既有开关的关系：
	///   · 总开关 `_enabled` = false ⇒ 图鉴叠加也不显示（最高优先级）；
	///   · 本开关只管**图鉴/详情面板**这一个面，与「显示僵尸冷却」(`_showZombieCd`)**相互独立**
	///     （战斗里关掉僵尸 CD、图鉴里仍可查满 CD；反之亦然）；
	///   · 静态值不参与「只显示 ≥5 秒」（它没有"剩余"概念，用 `AddLine` 写入 ⇒ Total=0）。
	/// </summary>
	private bool _showAlmanacCd = true;

	/// <summary>「图鉴显示冷却」的宿主配置键名（与 mod.json 逐字一致）。</summary>
	private const string HostKeyAlmanacCd = "showAlmanacCd";

	/// <summary>「图鉴显示冷却」在 user:// cfg 里的兜底键名。</summary>
	private const string AlmanacCdCfgKey = "feature_almanaccd";

	/// <summary>「图鉴显示冷却」勾选框节点名。</summary>
	private const string AlmanacCdCheckBoxName = "ModAlmanacCdCheckBox";

	/// <summary>图鉴详情面板上我们叠加的那行静态 CD 的节点名。</summary>
	private const string AlmanacCdLabelName = "ModAlmanacCdLabel";

	/// <summary>图鉴扫描节流（帧）。图鉴是暂停态 UI，30 帧足够。</summary>
	private const int AlmanacScanStride = 30;

	/// <summary>图鉴静态 CD 每行最多显示几条（多段僵尸如塞壬 3 段）。</summary>
	private const int AlmanacMaxRows = 3;

	/// <summary>图鉴静态 CD 叠加行的前缀（明确告诉玩家这是"满 CD"而不是当前剩余）。</summary>
	private const string AlmanacCdPrefix = "满CD：";

	/// <summary>
	/// 「只显示 ≥5 秒」的阈值（秒）。
	///
	/// 用户原话是"不显示低于 4.9 秒的" —— 因为显示格式是 `ToString("0.0")`，
	/// **4.9 是"能被格式化出来"的最小值**（4.86 会四舍五入成 "4.9"）。
	///
	/// ⚠️ 判定用的是**文本里解析出来的值**，而文本只有 1 位小数
	///   ⇒ `"4.9s"` 既有可能是 4.90、也有可能是 4.85~4.94 ⇒ **无法区分**。
	///   所以这里按用户字面要求处理：**解析值 &lt; 4.9 一律滤掉** ⇒ `"4.9s"` 会被滤掉
	///   （它代表的是"接近 5 秒但不足"的那一档）。
	///   想让"显示 4.9s 也保留"，把这里改成 4.89；
	///   想让"显示 5.0s 及以上才保留"，改成 4.95。
	/// </summary>
	private const double ShortTimerThresholdSeconds = 4.9;

	/// <summary>「只显示 ≥5 秒」的配置键名。</summary>
	private const string OnlyLongKey = "only_long_timers";

	/// <summary>9 类功能开关的**旧 user:// cfg** 键名（v1.24.0 起降级为兜底/兼容旧用户）。</summary>
	private static readonly string[] FeatureKeys =
	{
		"feature_load", "feature_obstacle", "feature_obstaclehp",
		"feature_spawn", "feature_othertimer", "feature_growth", "feature_produce",
		"feature_combat", "feature_level",
	};

	/// <summary>
	/// 9 类功能开关在**宿主配置**（mod.json 的 settings）里的键名 —— 下标与
	/// <see cref="FeatureKeys"/> / GetFeatureValue / SetFeatureValue **一一对应**（0..8）。
	///
	/// ★ v1.24.0（用户反馈「战斗设置页里的开关不保存，重进关卡又变回配置页的值」）：
	///   此前战斗页 11 个开关只写 user://HealthCooldownLine.cfg，宿主配置一个字节都没落盘；
	///   而 LoadEnabled()/RefreshSwitches() 会在启动与每次配置变更时用**宿主配置值**覆盖内存
	///   ⇒ 战斗页的改动下次必被还原。现在控件回调**同时写宿主配置（本表键名）与 cfg**，
	///   启动顺序改成「宿主配置优先，cfg 兜底」。
	///   ⚠️ 键名必须与 mod.json 的 settings.key 逐字一致，否则宿主 TrySave 会整批拒绝。
	/// </summary>
	private static readonly string[] FeatureHostKeys =
	{
		"showLoad", "showObstacle", "showObstacleHp",
		"showSpawn", "showOtherTimer", "showGrowth", "showProduce",
		"showCombat", "showLevel",
	};

	/// <summary>宿主配置里 11 个战斗页开关的键名（总开关 / 只显示≥5秒 / 9 类功能）。</summary>
	private const string HostKeyEnabled = "enabled";
	private const string HostKeyOnlyLong = "only_long_timers";

	/// <summary>宿主配置是否成功读到了开关（true ⇒ 不再用 user:// cfg 覆盖）。</summary>
	private bool _hostSwitchesLoaded;
	private bool _configFaultReported;
	private bool _checkBoxFaultReported;
	private bool _checkBoxReadyReported;

	// 新行的配色：装填中用青蓝（跟护盾的青、本体的红区分开），就绪用绿色
	private static readonly Color BusyColor = new Color(0.47f, 0.86f, 1.0f, 1.0f);   // 青蓝：正在装填
	private static readonly Color ReadyColor = new Color(0.35f, 1.0f, 0.42f, 1.0f);  // 绿色：已就绪
	private static readonly Color DisabledColor = new Color(0.75f, 0.75f, 0.75f, 1.0f); // 灰色：用尽/失效

	private XWModRuntimeContext _context;
	private SceneTree _tree;
	private Callable _tickCallable;
	private bool _connected;
	private bool _started;
	private int _frame;
	private bool _faultReported;
	// 诊断：每 100 次扫描打一条统计，防止刷屏
	private int _scanCount;
	private int _dbgChars;
	private int _dbgWithCannon;
	private int _dbgRunning;
	private int _dbgNoLabel;
	private int _dbgNoHealthComp;
	private bool _dbgNoCharReported;
	// 叠种分层：本帧内每个位置槽已占用的高度（用于多角色叠种时向上错开显示）
	private readonly System.Collections.Generic.Dictionary<string, float> _slotUsed
		= new System.Collections.Generic.Dictionary<string, float>();
	private bool _ownLineFaultReported;
	// 计时器诊断：每个「角色|键」首次出现时打一条原始值（已定案三个字段是字典，见 TryBuildInfo ②）
	private readonly System.Collections.Generic.HashSet<string> _timerKeysReported
		= new System.Collections.Generic.HashSet<string>();
	private bool _timerFaultReported;
	// 候选计时器角色「组件取不到」诊断（每个名字只报一次）
	private readonly System.Collections.Generic.HashSet<string> _timerMissingReported
		= new System.Collections.Generic.HashSet<string>();

	// 坑洞消失倒计时：字段查找缓存（按类型，含"找不到"）+ 诊断去重
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo> _craterFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo> _craterConfFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo>();
	private readonly System.Collections.Generic.HashSet<string> _craterReported
		= new System.Collections.Generic.HashSet<string>();

	// 咀嚼（ChomperComponent）诊断去重：每个角色名首次「真的在咀嚼」时打一条
	private readonly System.Collections.Generic.HashSet<string> _chewReported
		= new System.Collections.Generic.HashSet<string>();

	// 长大 / 周期事件 / 磁力消化 的诊断去重
	private readonly System.Collections.Generic.HashSet<string> _growReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _perReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _magReported
		= new System.Collections.Generic.HashSet<string>();
	// 磁力花盆消化 / 内卷投手弹数 的诊断去重（每角色名一次）
	private readonly System.Collections.Generic.HashSet<string> _digestReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _accumFireReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _prodReported
		= new System.Collections.Generic.HashSet<string>();

	/// <summary>
	/// IZM 血量产出：每株植物**历史上最多消耗掉的段数**（键 = 角色名）。
	///
	/// ⚠️ 为什么要记"历史最大值"：`hpNext` 是**阈值游标**，只在 `hitpoints &lt;= hpNext`
	///   时递减。刚种下时 `hpNext = 满血 − 一段`，血量若一直高于它，`hpNext` 就**不动**
	///   ⇒ 直接用它算会得出"剩余次数永远是满的"，而且治疗完全不影响它。
	///   但它对同一株植物是**单调递减**的，所以同一株的 `consumed` 只会变大、不会变小。
	///   取历史最大值（而不是当前值）是为了让总次数不因实例重建而漂移，
	///   剩余次数 = 历史最大值 − 当前已消耗，于是"治疗"不会让数字涨回去。
	/// </summary>
	private readonly System.Collections.Generic.Dictionary<string, int> _prodConsumedMax
		= new System.Collections.Generic.Dictionary<string, int>();

	/// <summary>IZM 血量产出：本条只报一次。</summary>
	private readonly System.Collections.Generic.HashSet<string> _izmProdReported
		= new System.Collections.Generic.HashSet<string>();

	/// <summary>泡椒罐子诊断：每条只报一次（v1.19.3）。</summary>
	private readonly System.Collections.Generic.HashSet<string> _jalaReported
		= new System.Collections.Generic.HashSet<string>();
	// 蓄能咖啡豆（角色级充能）
	private readonly System.Collections.Generic.HashSet<string> _chargeReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo[]> _chargeFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo[]>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo[]> _chargeFieldCache2
		= new System.Collections.Generic.Dictionary<Type, FieldInfo[]>();
	// 土豆雷/篮球/投石车「候选缺组件」诊断探针（每角色名一次）
	private readonly System.Collections.Generic.HashSet<string> _potatoProbed
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _bowlProbed
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _catProbed
		= new System.Collections.Generic.HashSet<string>();
	// 蓄能识别失败诊断探针（每角色名一次）
	private readonly System.Collections.Generic.HashSet<string> _chargeProbeReported
		= new System.Collections.Generic.HashSet<string>();
	// ★ v1.17.0：等级型植物（增压大喷菇 / 豆荚壳）——"等级与加速"类
	//   （与上面的蓄能类区分：那两套是"充能计时"，这两只是"叠种升级"）
	private readonly System.Collections.Generic.HashSet<string> _lvReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.Dictionary<Type, System.Reflection.FieldInfo[]> _lvFieldCache
		= new System.Collections.Generic.Dictionary<Type, System.Reflection.FieldInfo[]>();
	// 海草抓取 / 啃碑 诊断探针（每角色名一次）
	private readonly System.Collections.Generic.HashSet<string> _tkReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _gbReported
		= new System.Collections.Generic.HashSet<string>();
	// 召唤型角色"生成"诊断探针（每角色名一次）
	private readonly System.Collections.Generic.HashSet<string> _spawnReported
		= new System.Collections.Generic.HashSet<string>();
	// 速度/攻速倍率（需求 5）
	private readonly System.Collections.Generic.HashSet<string> _buffReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo> _buffTsCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo>();
	// 发射组件加成诊断探针（每角色名一次）
	private readonly System.Collections.Generic.HashSet<string> _fireReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.HashSet<string> _fireBoostedReported
		= new System.Collections.Generic.HashSet<string>();
	// 倍率段执行探测（v1.10.1）
	private readonly System.Collections.Generic.HashSet<string> _boostProbeReported
		= new System.Collections.Generic.HashSet<string>();
	// 发射值基线/变化监控（v1.10.3）
	private readonly System.Collections.Generic.Dictionary<string, double[]> _fireBaseline
		= new System.Collections.Generic.Dictionary<string, double[]>();
	private readonly System.Collections.Generic.HashSet<string> _fireChangedReported
		= new System.Collections.Generic.HashSet<string>();
	// 伤害缩放（damageScale）基线/变化（v1.10.5）
	private readonly System.Collections.Generic.Dictionary<string, double> _dmgBaseline
		= new System.Collections.Generic.Dictionary<string, double>();
	private readonly System.Collections.Generic.HashSet<string> _dmgChangedReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo> _dmgFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo>();
	// buff 清单诊断（v1.10.7，每角色首次"有 buff"时一次）
	private readonly System.Collections.Generic.HashSet<string> _buffListReported
		= new System.Collections.Generic.HashSet<string>();
	// 加成 buff 数值诊断（v1.10.9，每角色每键一次）
	private readonly System.Collections.Generic.HashSet<string> _buffValReported
		= new System.Collections.Generic.HashSet<string>();
	// 障碍物（v1.13.0）：血量文本字段 + 诊断探针
	private FieldInfo _fBodyText;
	private FieldInfo _fBodyState;
	private FieldInfo _fBodyLabel;
	private FieldInfo _fDamageInstance;
	private readonly System.Collections.Generic.HashSet<string> _obstacleHpReported
		= new System.Collections.Generic.HashSet<string>();
	// 猫窝加成落点探针（v1.11.1）：猫尾草类植物的候选字段快照与变化记录
	private FieldInfo _fSpriteTimeScale;
	private readonly System.Collections.Generic.Dictionary<string, double[]> _catProbe
		= new System.Collections.Generic.Dictionary<string, double[]>();
	private readonly System.Collections.Generic.HashSet<string> _catProbeReported
		= new System.Collections.Generic.HashSet<string>();
	// 猫尾草类"实测发射周期"（v1.11.2）：timer 归零间隔 = 真实攻速
	private readonly System.Collections.Generic.Dictionary<string, double> _catTimerLast
		= new System.Collections.Generic.Dictionary<string, double>();
	private readonly System.Collections.Generic.Dictionary<string, ulong> _catLastZeroMs
		= new System.Collections.Generic.Dictionary<string, ulong>();
	private readonly System.Collections.Generic.Dictionary<string, double> _catPeriod
		= new System.Collections.Generic.Dictionary<string, double>();
	private readonly System.Collections.Generic.Dictionary<string, double> _catPeriodLast
		= new System.Collections.Generic.Dictionary<string, double>();
	private readonly System.Collections.Generic.HashSet<string> _catPeriodReported
		= new System.Collections.Generic.HashSet<string>();
	// 猫尾草类"动画时间缩放"（v1.11.3）★ 猫窝加成的真实落点
	private readonly System.Collections.Generic.Dictionary<string, double> _catAnimTs
		= new System.Collections.Generic.Dictionary<string, double>();
	// **所有角色**的动画时间缩放（v1.11.4，覆盖其他加速源）
	private readonly System.Collections.Generic.Dictionary<string, double> _animTsAll
		= new System.Collections.Generic.Dictionary<string, double>();
	// 变换异常诊断探针（每类型一次）
	private readonly System.Collections.Generic.HashSet<string> _xformOddReported
		= new System.Collections.Generic.HashSet<string>();
	// 核弹磁力菇（核能充能）诊断探针与字段缓存
	private readonly System.Collections.Generic.HashSet<string> _armReported
		= new System.Collections.Generic.HashSet<string>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo[]> _armFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo[]>();

	/// <summary>
	/// 全部 35 个带 CharacterTimerComponent 的角色（清单：mod/带计时器组件角色清单.md，
	/// 逐条核对过 35/35、组件 InstanceId 均为 character.timer）。
	/// 用于诊断：候选角色上场但 GetRuntime 取不到组件时，报出来定案 InstanceId 问题。
	/// </summary>
	private static readonly System.Collections.Generic.HashSet<string> TimerCandidates
		= new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
	{
		"MedicPlantern", "PlantCaltropMelon", "PlantCaltropZ", "PlantCatTailZ",
		"PlantChomperZ", "PlantGatlingPeaZ", "PlantGoldCat", "PlantHurtTallnut",
		"PlantHypnoShroomShooter", "PlantInsaniKelp", "PlantKelpMine", "PlantMedicPot",
		"PlantMininut", "PlantPeaWell", "PlantPeashooterZ", "PlantPotQX",
		"PlantPotVampire", "PlantPumpkinNut", "PlantRobot", "PlantSnowManPea",
		"PlantSunFlowerZ", "PlantSunTransfer", "PlantThreePeaterZ", "PlantTorchwoodZ",
		"PlantWallnutZ", "ZombieAircraft", "ZombieGargantuarWallnutZ",
		"ZombieImpPeashooterZ", "ZombieImpScaredy", "ZombieSoccer",
		"GraveStoneTargetHealth", "TimeBomb", "TimeNuke", "CraterG", "ItemMegaFire"
	};
	// 诊断用：本次扫描里遇到的角色名（最多记 10 个）
	private readonly System.Collections.Generic.List<string> _dbgNames
		= new System.Collections.Generic.List<string>();
	private readonly System.Collections.Generic.List<string> _dbgDumped
		= new System.Collections.Generic.List<string>();

	// 反射缓存（每帧别反复查字段）
	private FieldInfo _fRunning, _fWait, _fCurrent;
	// 土豆雷 / 篮球 / 投石车 / 命名计时器 / 大嘴花咀嚼 / 长大 / 周期事件 / 磁力消化
	private FieldInfo _fPotatoRun, _fPotatoRemain;
	private FieldInfo _fBowlHit, _fBowlMax;
	private FieldInfo _fCatCur, _fCatMax;
	private FieldInfo _fTimerRun, _fTimerWait, _fTimerCur;
	private FieldInfo _fChompChew, _fChompTime, _fChompCur, _fChompTimer;
	private FieldInfo _fGrowTimer, _fGrowReach, _fGrowTimes;
	private FieldInfo _fPerStaticTime, _fPerTimer;
	private FieldInfo _fMagBreakTotal, _fMagBreakTimer, _fMagArmor;
	// ★ v1.25.0：两处「角色类上的字段」（不是组件）——磁力花盆的消化计时、内卷投手的可累积弹数
	//   （都按**角色类型**缓存，见 GetDigestFields / GetAccumFireFields）
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo[]> _digestFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo[]>();
	private readonly System.Collections.Generic.Dictionary<Type, FieldInfo[]> _accumFireFieldCache
		= new System.Collections.Generic.Dictionary<Type, FieldInfo[]>();
	private FieldInfo _fProdTimer, _fProdEffInterval, _fProdInterval, _fProdType;
	/// <summary>IZM 血量产出的阈值游标与步长（v1.18.0 新增，见 ProduceComponent 的注释）。</summary>
	private FieldInfo _fProdHpNext, _fProdHpNextInterval;
	private FieldInfo _fTkCur, _fTkMax;
	private FieldInfo _fGraveDur, _fGraveRun, _fGraveStart;
	private FieldInfo _fAtkInterval, _fAtkTimer, _fAtkIntervalBase;
	private FieldInfo _fBuffDict;
	private FieldInfo _fFireTimeScale, _fFireIntervalBase, _fFireInterval, _fFireTimer;
	private FieldInfo _fFireNum, _fFireCurNum;
	private bool _reflectionReady;
	private bool _reflectionFailed;

	/// <summary>
	/// 入口初始化。
	/// ⚠️ 接口签名是 <c>void</c>（不是 bool）—— 编译报 CS0738 就是这个。
	/// 失败靠"抛异常"表达，而抛了会整包回滚，所以这里必须自己吞掉所有异常。
	/// </summary>
	
	// ============================================================ 配置面板接线
	// mod.json 声明了 enableLog（bool，默认 false）。老宿主没有 context.Settings 时吞异常返回 false。
	// 用 Get<object>：宿主把值存成 Dictionary<string, object>，直接 Get<bool> 可能抛 InvalidCastException。
	private static bool ReadLogSetting(XWModRuntimeContext context)
	{
		try
		{
			if (context == null) { return false; }
			object v = context.Settings.Get<object>("enableLog");
			if (v is bool b) { return b; }
			if (v is string s && bool.TryParse(s, out bool sb)) { return sb; }
			if (v is System.Text.Json.JsonElement je)
			{
				if (je.ValueKind == System.Text.Json.JsonValueKind.True) { return true; }
				if (je.ValueKind == System.Text.Json.JsonValueKind.False) { return false; }
			}
			return false;
		}
		catch { return false; }
	}


	// ============================================================ 配置面板接线（P2-4）
	//
	// 7 个开关全部搬到「Mod 配置」面板。策略：**面板值优先，取不到就保留原有
	// user://HealthCooldownLine.cfg 的值**（老宿主 / 键缺失时不改变既有行为）。
	// 值可能是 bool / string / JsonElement（宿主存 Dictionary<string, object>），统一稳健转换。
	private static bool? TryReadSwitch(XWModRuntimeContext context, string key)
	{
		try
		{
			if (context == null) { return null; }
			object v = context.Settings.Get<object>(key);
			if (v is bool b) { return b; }
			if (v is string s && bool.TryParse(s, out bool sb)) { return sb; }
			if (v is System.Text.Json.JsonElement je)
			{
				if (je.ValueKind == System.Text.Json.JsonValueKind.True) { return true; }
				if (je.ValueKind == System.Text.Json.JsonValueKind.False) { return false; }
			}
			return null;
		}
		catch { return null; }
	}

	/// <summary>读取快捷键字符（取配置字符串的第一个字符，默认 H）。</summary>
	/// <summary>读「是否修改战斗选项界面」设置（bool，默认开）。</summary>
	private void ReadModifyPanelSetting(XWModRuntimeContext context)
	{
		try
		{
			if (context == null) { return; }
			object v = context.Settings.Get<object>(KModifyPanel);
			if (v is bool b) { _modifyOptionPanel = b; }
			else if (v is string s && bool.TryParse(s, out bool sb)) { _modifyOptionPanel = sb; }
			else if (v is System.Text.Json.JsonElement je
				&& (je.ValueKind == System.Text.Json.JsonValueKind.True || je.ValueKind == System.Text.Json.JsonValueKind.False))
			{
				_modifyOptionPanel = je.GetBoolean();
			}
		}
		catch { }
	}

	private string ReadHotkey()
	{
		try
		{
			object v = _context == null ? null : _context.Settings.Get<object>(KToggleHotkey);
			string s = null;
			if (v is string str) { s = str; }
			else if (v is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.String) { s = je.GetString(); }
			if (!string.IsNullOrWhiteSpace(s)) { return s.Trim(); }
		}
		catch { }
		return "";
	}

	/// <summary>
	/// 快捷键：一键开关"CD 显示总开关"（_enabled）。
	/// ⚠️ 无源生成器 ⇒ 不能用 _Input，只能在这里轮询 Input.IsKeyPressed + 自记上一帧实现"刚按下"。
	/// ⚠️ 用独立的一条 process_frame 连接，不动原有主循环（降低风险）。
	/// </summary>
	/// <summary>
	/// 把配置里存的按键串解析成 Godot `Key`。
	/// ★ 2026-10-13 新增（真机 bug）：原实现取 `key[0]` 当 Key —— 单字符（A/Z/5）碰巧正确，
	///   但枚举名键（VolumeUp / VolumeDown / Pageup / F11 …）会**退化成首字母**
	///   （录"手机音量+"实际轮询字母 V）⇒ 按音量键毫无反应、只动了系统音量。
	///   这里单字符与枚举名两条路都走对。
	/// </summary>
	private static Key ParseKeySetting(string s)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(s)) { return Key.None; }
			s = s.Trim();
			if (s.Length == 1)
			{
				int code = s[0];
				if (code >= 32 && code <= 126) { return (Key)code; }
				return Key.None;
			}
			if (Enum.TryParse(s, true, out Key k)) { return k; }
			return Key.None;
		}
		catch { return Key.None; }
	}

	private void OnHotkeyTick()
	{
		try
		{
			// ★ v1.21.2：键位录制会话期间跳过（防录到的键被当快捷键执行）
			Node _r = _tree != null && GodotObject.IsInstanceValid(_tree) ? _tree.Root : null;
			if (_r != null && _r.HasMeta("__mod_keybind_capturing")) { _hotkeyPrev = false; return; }
			string key = ReadHotkey();
			if (string.IsNullOrEmpty(key)) { return; }
			// ★ 2026-10-13 修：原 `char ch = key[0]` 对 VolumeUp/VolumeDown 这类
			//   枚举名键会退化成首字母（录"手机音量+"实际轮询字母 V）⇒ 改用 ParseKeySetting。
			Key hk = ParseKeySetting(key);
			if (hk == Key.None) { return; }

			bool down = false;
			try { down = Input.IsKeyPressed(hk); } catch { }
			if (down && !_hotkeyPrev)
			{
				_enabled = !_enabled;
				// ★ v1.24.0：快捷键与勾选框走**同一条持久化**，否则"按一次 H 就永久改状态"
				//   但重启后又变回去 —— 玩家会当成"设置没保存"（本次用户的原始抱怨）。
				// ⚠️ 但**配置页正开着时必须跳过写盘**：宿主配置页是「草稿 + 显式保存」机制，
				//   页面的 XWModSettingsEditor 在打开时抓了一份 fingerprint；此时我们用 TrySave
				//   改盘 ⇒ 玩家之后点页面「保存」会整批失败并弹「配置已被其他操作修改，请重新打开菜单」。
				//   （实测依据：XWModToolsPanel.cs:5607 editor.TrySave(draft) + XWModSettingsService.cs:695-698）
				//   这种情况下本次只做会话内开关，不动配置。
				if (HostConfigPageOpen()) { Info("配置页开着 ⇒ 快捷键只切本次会话，不写盘（避免页面保存被指纹校验拒绝）。"); }
				else { PersistSwitch(HostKeyEnabled, _enabled); }
				Info("快捷键 " + key + " 切换 CD 显示总开关 → " + (_enabled ? "开" : "关"));
				// 同步游戏内的勾选框（若存在），避免界面与状态不一致
				try
				{
					Node root = _tree == null ? null : _tree.Root;
					Node cb = root == null ? null : FindNodeByName(root, OptionCheckBoxName);
					if (cb is BaseButton bb && GodotObject.IsInstanceValid(bb)) { bb.SetPressedNoSignal(_enabled); }
				}
				catch { }
			}
			_hotkeyPrev = down;
		}
		catch { }
	}

	/// <summary>按名字在子树里找节点（避免依赖具体层级）。</summary>
	private static Node FindNodeByName(Node root, string name)
	{
		try
		{
			if (root == null || !GodotObject.IsInstanceValid(root)) { return null; }
			if (root.Name == name) { return root; }
			foreach (Node c in root.GetChildren())
			{
				Node r = FindNodeByName(c, name);
				if (r != null) { return r; }
			}
		}
		catch { }
		return null;
	}


	/// <summary>
	/// 从**宿主配置**重读 11 个战斗页开关。返回 true = 至少读到一个宿主值
	/// （宿主配置可用 ⇒ 调用方**不得**再用 user:// cfg 覆盖）。
	/// ★ v1.24.0：返回值即"宿主配置可用性"，启动顺序靠它决定是否走 cfg 兜底。
	/// </summary>
	private bool RefreshSwitches(XWModRuntimeContext context)
	{
		bool any = false;
		bool? r;
		r = TryReadSwitch(context, HostKeyEnabled);     if (r.HasValue) { _enabled = r.Value; any = true; }
		r = TryReadSwitch(context, "showLoad");         if (r.HasValue) { _showLoad = r.Value; any = true; }
		r = TryReadSwitch(context, "showObstacle");     if (r.HasValue) { _showObstacle = r.Value; any = true; }
		r = TryReadSwitch(context, "showObstacleHp");   if (r.HasValue) { _showObstacleHp = r.Value; any = true; }
		r = TryReadSwitch(context, "showSpawn");        if (r.HasValue) { _showSpawn = r.Value; any = true; }
		r = TryReadSwitch(context, "showOtherTimer");   if (r.HasValue) { _showOtherTimer = r.Value; any = true; }
		// ★ v1.21.0：补齐 mod.json 此前缺失的 5 个开关（代码一直支持，配置页漏暴露）
		r = TryReadSwitch(context, "showGrowth");       if (r.HasValue) { _showGrowth = r.Value; any = true; }
		r = TryReadSwitch(context, "showProduce");      if (r.HasValue) { _showProduce = r.Value; any = true; }
		r = TryReadSwitch(context, "showCombat");       if (r.HasValue) { _showCombat = r.Value; any = true; }
		r = TryReadSwitch(context, "showLevel");        if (r.HasValue) { _showLevel = r.Value; any = true; }
		r = TryReadSwitch(context, HostKeyOnlyLong);    if (r.HasValue) { _onlyLongTimers = r.Value; any = true; }
		// ★ v1.26.0「显示僵尸冷却」（独立开关，不属于 9 类）
		r = TryReadSwitch(context, HostKeyZombieCd);    if (r.HasValue) { _showZombieCd = r.Value; any = true; }
		// ★ v1.28.0「僵尸显示加成」（默认关）
		r = TryReadSwitch(context, HostKeyZombieBoost); if (r.HasValue) { _showZombieBoost = r.Value; any = true; }
		// ★ v1.27.0「图鉴显示冷却」（独立开关，只管图鉴/详情面板）
		r = TryReadSwitch(context, HostKeyAlmanacCd);   if (r.HasValue) { _showAlmanacCd = r.Value; any = true; }
		return any;
	}

	private static void OnSettingsChanged(System.Collections.Generic.IReadOnlyList<string> keys) { }

public void Initialize(XWModRuntimeContext context)
	{
			_context = context;   // ★ v1.24.0：提前赋值（控件回调/保存助手要它）
			try { SponsorQrRoot = context.PackageRoot; } catch { }
			try
			{
				if (context?.Settings != null && !_settingsSubscribedHcl)
				{
					context.Settings.Changed += OnRuntimeSettingsChanged;
					_settingsSubscribedHcl = true;
				}
			}
			catch { }
			EnableInfoLog = false;   // ★ 2026-10-14 用户要求：默认关闭所有日志（原：EnableInfoLog = ReadLogSetting(context)）

			// ★ v1.24.0（用户反馈：战斗设置页的开关重进关卡就变回配置页的值）——
			//   启动顺序改为「**宿主配置优先，user://HealthCooldownLine.cfg 只兜底**」：
			//   · 宿主配置可用（11 个键都能读到）⇒ 一切以宿主配置为准，绝不再被 cfg 覆盖；
			//   · 只有老宿主 / 配置异常（读不到任何宿主值）时才读 cfg，保持旧用户习惯。
			_hostSwitchesLoaded = RefreshSwitches(context);
			if (!_hostSwitchesLoaded) { LoadEnabled(); }
			ReadModifyPanelSetting(context);   // 是否修改「战斗选项」界面

			// 快捷键：独立一条 process_frame 连接，不干扰主循环
			try
			{
				_tree = Engine.GetMainLoop() as SceneTree;
				if (_tree != null && !_hotkeyConnected)
				{
					_hotkeyTick = Callable.From(new Action(OnHotkeyTick));
					_tree.Connect("process_frame", _hotkeyTick);
					_hotkeyConnected = true;
					Info("快捷键总开关已挂载：" + ReadHotkey());
				}
			}
			catch { }
		try
		{
			_context = context;
			_frame = 0;
			_faultReported = false;
			string root = (context == null) ? "<null>" : context.PackageRoot;
			Info("初始化完成；PackageRoot=" + root
				+ "。将在血条下方追加一行，显示 character.cannon 的装填剩余时间。");
		}
		catch (Exception ex)
		{
			// 绝不能抛：抛了整包回滚。
			// ★ v1.25.1：这里原来**无条件** GD.PrintErr（绕过了日志开关）⇒ 用户要求"去掉日志"后
			//   这是仅剩的两处会往 godot.log 写字的漏点之一，现改为受 EnableInfoLog 控制。
			if (EnableInfoLog)
			{
				try { GD.PrintErr(LogPrefix + "Initialize 异常（已吞）：" + ex.Message); } catch { }
			}
		}
	}

	public void OnAllModsLoaded()
	{
		try
		{
			if (_started)
			{
				return;
			}
			_tree = Engine.GetMainLoop() as SceneTree;
			if (_tree == null)
			{
				Warn("拿不到 SceneTree，倒计时行不会生效（游戏其余部分不受影响）。");
				return;
			}
			_tickCallable = Callable.From(new Action(OnProcessFrame));
			_tree.Connect("process_frame", _tickCallable);
			_connected = true;
			_started = true;
			// ★ v1.24.0：**不再无条件 LoadEnabled()** —— 宿主配置读到了就以它为准，
			//   cfg 仅在宿主配置不可用时兜底（否则这里会把战斗页刚存进宿主配置的值又盖回去）。
			if (!_hostSwitchesLoaded) { LoadEnabled(); }
			Info("已挂载 process_frame（每 " + ScanStride + " 帧扫一次）。倒计时显示当前："
				+ (_enabled ? "开" : "关") + "（开关来自"
				+ (_hostSwitchesLoaded ? "宿主配置（mod.json settings）" : "user://HealthCooldownLine.cfg 兜底")
				+ "，战斗设置页里的改动会立即写回宿主配置）。");
		}
		catch (Exception ex)
		{
			Warn("OnAllModsLoaded 异常（已吞）：" + ex.Message);
		}
	}

	public void Shutdown()
	{
		try
		{
			if (_connected && _tree != null && GodotObject.IsInstanceValid(_tree))
			{
				_tree.Disconnect("process_frame", _tickCallable);
			if (_tree != null && GodotObject.IsInstanceValid(_tree) && _hotkeyConnected)
			{
				try { _tree.Disconnect("process_frame", _hotkeyTick); } catch { }
				_hotkeyConnected = false;
			}
			}
		}
		catch (Exception ex)
		{
			Warn("Shutdown 断开 process_frame 异常（已吞）：" + ex.Message);
		}
		finally
		{
			_connected = false;
			_started = false;
		}
	}

	// ---------------------------------------------------------------- 每帧

	private void OnProcessFrame()
	{
		try
		{
			// ★ 2026-10-13（用户实测"CD 按钮有时看得到有时看不到"）：注入路径存在竞态
			//   （谁先建列 / 谁先扫到对话框）。这里加一条**独立守候**：只看"对话框在不在 + 按钮在不在"，
			//   缺就补 —— 不再依赖 TryEnsureOptionCheckBox 那条链是否走到尾部。
			ulong _bf = Engine.GetProcessFrames();
			if (_bf - _cdBtnEnsureFrame >= 30UL)
			{
				_cdBtnEnsureFrame = _bf;
				EnsureCdButtonOnly();
			}
		}
		catch { }

		// ★ v1.27.0：图鉴/详情面板的**静态 CD 叠加行**（30 帧一次；图鉴是暂停态 UI，够用）。
		//   必须放在下面那条 `_frame % ScanStride` 早退**之前**，否则会被战斗扫描节流吃掉。
		try
		{
			Engine.GetProcessFrames();
			ulong _af = Engine.GetProcessFrames();
			if (_af - _almanacEnsureFrame >= (ulong)AlmanacScanStride)
			{
				_almanacEnsureFrame = _af;
				TickAlmanacCd();
			}
		}
		catch { }

		try { MaintainCdPanelPause(); } catch { }   // ★ 面板暂停每帧维持（设一次会被别处改回）
		try { SponsorQrInjector.Tick(Engine.GetMainLoop() as SceneTree, "血条·装填倒计时", SponsorQrRoot, "Resources/SponsorQR.png"); } catch { }
		try
		{
			_frame++;
			if (_frame % ScanStride != 0)
			{
				return;
			}
			if (_tree == null || !GodotObject.IsInstanceValid(_tree))
			{
				return;
			}
			Node root = _tree.Root;
			if (root == null || !GodotObject.IsInstanceValid(root))
			{
				return;
			}
			_dbgChars = 0; _dbgWithCannon = 0; _dbgRunning = 0; _dbgNoLabel = 0;
			_dbgNoHealthComp = 0;
			_dbgNames.Clear();
			_slotUsed.Clear();   // 叠种分层每帧重建（同一帧内按树顺序确定谁在上/谁在下，跨帧稳定）
			ScanRecursive(root);
			_scanCount++;
			// 每 100 次扫描（约 1000 帧）汇报一次，能看清到底扫到了什么
			if (_scanCount % 100 == 0)
			{
				Info("诊断：角色=" + _dbgChars + " 带加农炮=" + _dbgWithCannon
					+ " 正在装填=" + _dbgRunning + " 取不到血条组件=" + _dbgNoHealthComp
					+ " 拿不到血条标签=" + _dbgNoLabel
					+ " | 本次遇到的角色：" + string.Join(", ", _dbgNames.ToArray()));
			}
		}
		catch (Exception ex)
		{
			if (!_faultReported)
			{
				_faultReported = true;
				Warn("扫描异常（本条只报一次）：" + ex.Message);
			}
		}
	}

	private void ScanRecursive(Node node)
	{
		if (node == null || !GodotObject.IsInstanceValid(node))
		{
			return;
		}
		// 设置页对话框：BattleOption 一进树就注入开关（幂等，对话框每次打开重新实例化也覆盖）
		try
		{
			// 兼容实例化重名后缀（BattleOption2 之类），用 StartsWith 而非精确等值
			if (node.Name.ToString().StartsWith(OptionRootName, StringComparison.Ordinal))
			{
				TryEnsureOptionCheckBox(node);   // ★ 面板注入（v1.22.0：不再由设置控制，用户要求直接出现在设置页）
			}
		}
		catch (Exception exOpt)
		{
			if (!_checkBoxFaultReported)
			{
				_checkBoxFaultReported = true;
				Warn("设置页开关注入异常（本条只报一次）：" + exOpt.Message);
			}
		}
		if (node is TowerDefenseCharacter character)
		{
			_dbgChars++;
			try
			{
				TowerDefenseCharacterConfig c = character.config;
				if (c != null && _dbgNames.Count < 10)
				{
					string nm = c.name;   // TowerDefenseCharacterConfig 只有 name 这一个名字字段
					if (!string.IsNullOrEmpty(nm) && !_dbgNames.Contains(nm))
					{
						_dbgNames.Add(nm);
					}
					// 名字里带 Cannon 的角色：把它的组件全列出来（每种只报一次）
					if (nm != null && nm.Contains("Cannon") && !_dbgDumped.Contains(nm))
					{
						_dbgDumped.Add(nm);
						DumpComponents(character, nm);
					}
				}
			}
			catch { }
			ApplyToCharacter(character);
		}
		Godot.Collections.Array<Node> children = node.GetChildren();
		for (int i = 0; i < children.Count; i++)
		{
			ScanRecursive(children[i]);
		}
	}

	// ---------------------------------------------------------------- 核心

	private void ApplyToCharacter(TowerDefenseCharacter character)
	{
		try
		{
			// 总开关关闭：收起全部自建行，不再读组件
			if (!_enabled)
			{
				HideAllLines(character);
				return;
			}

			// ★★ v1.27.0：**图鉴/详情面板里的预览角色**（`InformationPanel.InitPacket` 实例化，
			//   `inGame = false`、`SetMainStateMachineDispatchEnabled(false)`）——
			//   它不跑战斗循环 ⇒ 所有 `timer/timerRemaining` 永不推进、停在初始值
			//   ⇒ 我们"剩余 = 总 − 已过"算出来的是**假倒计时**（例如毁灭菇恒显示 25~30s 不动）。
			//   所以预览角色一律收起运行时行，图鉴改走**静态 CD 通道**（见 TickAlmanacCd）。
			//   ⚠️ 战斗内角色 `inGame == true`，不受影响。
			bool previewOnly = false;
			try { previewOnly = !character.inGame; } catch { }
			if (previewOnly)
			{
				HideAllLines(character);
				return;
			}

			// ★ 收集式显示（v1.7.0）：一个角色可以有**多行**数值——例：阳光菇=长大+阳光、
			//   核弹磁力菇=装填+消化、僵尸大嘴花=生成+咀嚼。每行独立 Label（颜色可不同），
			//   不再"命中即独占返回"。
			var lines = new System.Collections.Generic.List<(string Text, Color Color, double Total)>();

			// 诊断（v1.8.1）：角色一旦出现"变换异常"（负缩放/旋转/斜切——魅惑僵尸等翻转角色），
			//   首次遇到就打一条完整变换信息 —— 用于定位"文字镜像"的真实实现方式。
			try
			{
				Vector2 gsc2 = character.GlobalScale;
				float gr2 = character.GlobalRotation;
				float gsk2 = character.Skew;
				if (gsc2.X < 0f || gsc2.Y < 0f || System.Math.Abs(gr2) > 0.001f
					|| System.Math.Abs(gsk2) > 0.001f)
				{
					string tn2 = character.GetType().Name + "|odd";
					if (_xformOddReported.Add(tn2))
					{
						Info("变换异常[" + character.GetType().Name + "]：Scale=" + character.Scale
							+ " Rotation=" + character.Rotation.ToString("0.###")
							+ " Skew=" + gsk2.ToString("0.###")
							+ " GlobalScale=" + character.GlobalScale
							+ " GlobalRotation=" + gr2.ToString("0.###"));
					}
				}
			}
			catch { }

			// 猫窝加成落点探针（v1.11.1，诊断用）：猫尾草类植物的候选加速字段变化监控
			ProbeCatBoostFields(character, SafeCharName(character));

			// 坑洞类（角色级字段 dieDownTimer，非组件；坑洞可能没有组件集）
			TryCollectCraterInfo(character, lines);

			// 障碍物血量（v1.13.0：坑洞/墓碑/炸弹核弹/大火的"血量 X"）
			TryCollectObstacleHp(character, SafeCharName(character), lines);

			// ★ v1.15.8：Godot Timer 型"消失倒计时"（蜘蛛网 BungiTargetSP 等限时物件）
			TryCollectGodotTimerLine(character, lines);

			// 组件链（加农炮/计时器/咀嚼/长大/周期/消化/产出/土豆雷/篮球/投石车/蓄能）
			//   （其中 ⑩ 段负责"等级型植物"的等级显示）
			ComponentManager components = character.componentManager;
			if (components != null && lines.Count < MaxTotalLines)
			{
				TryCollectInfo(components, character, SafeCharName(character), lines);
			}

			// ★ v1.20.0：「只显示 ≥5 秒」过滤 —— **按「总时长」判定**（用户 2026-10-06 明确）。
			//
			//   ── 语义（与 v1.19.x 不同）────────────────────────────────────
			//     旧：显示的**剩余秒数** < 4.9 ⇒ 那一行隐藏
			//         （长计时器会在最后 4.8 秒突然消失）
			//     新：该计时器的**总时长** < 4.9 ⇒ **整行从头到尾都不显示**；
			//         长计时器从满值一路显示到 0.0s。
			//   例：加农炮装填 15s（总 15 ≥ 4.9）⇒ 显示 15.0 → 0.0；
			//       某个 3 秒的小冷却（总 3 < 4.9）⇒ 从头到尾都不出现在屏幕上。
			//
			//   ── 怎么拿到总时长 ───────────────────────────────────────────
			//     每行第三个字段 `Total`：由 `AddTimer(lines, 文本, 颜色, 总时长)` 写入；
			//     非计时行走 `AddLine(...)` ⇒ Total = 0 ⇒ **永不参与过滤**。
			//     （不再靠解析显示文本里的秒数 —— 那只能得到"剩余"，拿不到"总时长"。）
			if (_onlyLongTimers)
			{
				for (int fi = lines.Count - 1; fi >= 0; fi--)
				{
					double tot = lines[fi].Total;
					if (tot > 0.0 && tot < ShortTimerThresholdSeconds)
					{
						lines.RemoveAt(fi);
					}
				}
			}

			if (lines.Count == 0)
			{
				HideAllLines(character);
				return;
			}
			ShowLines(character, lines);
		}
		catch (Exception ex)
		{
			if (!_faultReported)
			{
				_faultReported = true;
				Warn("读取角色组件异常（本条只报一次）：" + ex.Message);
			}
		}
	}

	/// <summary>
	/// 把若干行文字显示到该角色上（v1.7.0：多 Label 方案）。
	///   · 每行一个独立 Label ⇒ 各行的颜色可以不同（就绪绿 / 进行中青蓝 可混排）；
	///   · 叠种兼容：同一位置上已有角色在显示时，本角色的整组行**向上错开**
	///     （阳光豆叠阳光菇、多个同格植物等，互不遮挡）；
	///   · 位置基准不变：第一行仍贴血条 HP 行上方（-38），更多行向上生长。
	/// </summary>
	private void ShowLines(TowerDefenseCharacter character,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		Label[] labels = EnsureOwnLines(character);
		if (labels == null)
		{
			_dbgNoLabel++;
			return;
		}

		// 叠种分层：按角色全局位置（量化到 8px 网格）记录"本帧该位置已占用的高度"
		float lift = 0f;
		string slot = SlotKey(character);
		if (slot != null)
		{
			_slotUsed.TryGetValue(slot, out lift);
			_slotUsed[slot] = lift + lines.Count * LineHeight + 2f;
		}

		// 文字镜像/旋转修复（v1.8.1 增强）：角色节点的"翻转"可能两种实现——
		//   (a) Scale.X = -1（负缩放）；(b) Rotation ≈ π（180°旋转，视觉上同样是"文字镜像/倒转"）。
		//   两种都抵消：Scale 取符号反向、Rotation 取负值。
		float gsx = 1f, gsy = 1f, gr = 0f;
		Vector2 cgp = Vector2.Zero;
		try
		{
			Vector2 gsc = character.GlobalScale;
			gsx = gsc.X;
			gsy = gsc.Y;
			gr = character.GlobalRotation;
			cgp = character.GlobalPosition;
		}
		catch { }
		Vector2 fixScale = new Vector2((gsx < 0f) ? -1f : 1f, (gsy < 0f) ? -1f : 1f);
		float fixRot = (System.Math.Abs(gr) > 0.001f) ? -gr : 0f;
		// ★ v1.29.0地形跟随（修复「屋顶地图左侧斜坡格上 CD行不跟地形」）：
		//以前锚点一律用角色**逻辑坐标** cgp.Y；但角色的「视觉脚底」在斜坡格上并不在逻辑 Y上：
		//精灵组 `SpriteGroup.Position.Y = -z`（TowerDefenseCharacter.ApplySpriteGroupZPosition），
		//落地时 `z == groundHeight`（TowerDefenseGroundItemBase.groundHeight的 setter同步），
		//而屋顶地图第1~5列的地形高度曲线采样值是负的（第1列 -100~-80 …第5列 -20~0）
		// ⇒精灵与原生血条整体下移，本 Mod的 CD行却留在平台行高上，斜坡上最多错位100px。
		// ⇒锚点改成**与原生血条同源**的 spriteGroup全局 Y（见 ResolveVisualAnchorY）。
		//平地（z=0）时新值 ==旧值，行为完全不变。
		float baseY = cgp.Y;
		try { baseY = ResolveVisualAnchorY(character, cgp.Y); } catch { }

		// v1.11.6：双格植物（寒冰/毁灭加农炮、热狗射手等）——角色原点在左格，行标签右移半格，
		//   让文字"居中到两格中间"。
		float dwShift = 0f;
		try
		{
			if (IsDoubleWidth(SafeCharName(character)))
			{
				dwShift = DoubleWidthShift;
			}
		}
		catch { }

		for (int i = 0; i < labels.Length; i++)
		{
			Label lbl = labels[i];
			if (lbl == null || !GodotObject.IsInstanceValid(lbl))
			{
				continue;
			}
			if (i < lines.Count)
			{
				lbl.Visible = true;
				lbl.Text = lines[i].Text;
				lbl.AddThemeColorOverride("font_color", lines[i].Color);
				lbl.Scale = fixScale;   // 抵消角色节点的翻转
				lbl.Rotation = fixRot;  // 抵消角色节点的旋转（180°旋转同样表现为"文字镜像"）
				// ★ v1.8.3：位置改用**全局坐标**——父节点翻转（Scale.X=-1）会把局部 position.x 一起镜像
				//   （Label 左边缘 -80 变 +80 ⇒ 文字被甩到角色右侧很远，截图实证）；全局坐标不受父变换影响。
				//   经验修正：之前"中心在 0 所以位置不受镜像影响"的推断**是错的**——镜像作用于
				//   Label 的左上角坐标，不是中心。
				lbl.GlobalPosition = new Vector2(
					cgp.X - 80f + dwShift,
					baseY - 38f - lift - i * LineHeight);
				lbl.Size = new Vector2(160f, LineHeight);
			}
			else if (lbl.Visible)
			{
				lbl.Visible = false;
			}
		}
	}

	/// <summary>
	/// ★ v1.29.0：把文字锚点的 Y从**逻辑坐标**换成**视觉脚底坐标**（斜坡/台阶地图跟随地形）。
	///
	///为什么用 spriteGroup而不是 `character.z`：
	/// ·游戏原生血条（`ShowHealthComponent.TryGetSharedDrawCenter`，ShowHealthComponent.cs:749）
	///的锚点是 `parent.GetLogicalGlobalTransform(_viewHost) * showHealthOffset`，
	///而 `_viewHost = parent.spriteGroup`（同文件 :211）⇒ **原生血条跟着精灵组走**；
	/// · `showHealthOffset`默认 `Vector2.Zero`（TowerDefenseCharacter.cs:299），所以原生血条
	///的中心 Y就是 spriteGroup的全局 Y；本 Mod的 CD行以它为基准再 -38才是「贴在血条上方」。
	/// ·斜坡格上 `spriteGroup.Position.Y = -z`、`z = groundHeight`（负值）⇒ spriteGroup下移，
	///这正好是玩家看到的「植物/僵尸脚底」高度。
	///兜底：个别角色没有 SpriteGroup子节点时退回 `逻辑Y - z`（z落地时等于 groundHeight）。
	///取不到（角色已释放等）时返回逻辑 Y，行为与 v1.28.0完全一致。
	/// </summary>
	private static float ResolveVisualAnchorY(TowerDefenseCharacter character, float logicalY)
	{
		try
		{
			if (character == null) { return logicalY; }
			Node2D sg = character.spriteGroup;
			if (sg != null && GodotObject.IsInstanceValid(sg))
			{
				return sg.GlobalPosition.Y;
			}
			return logicalY - (float)character.z;
		}
		catch { return logicalY; }
	}

	/// <summary>叠种分组用的槽位键（角色全局位置量化到 8px 网格）。</summary>
	private string SlotKey(TowerDefenseCharacter character)
	{
		try
		{
			Vector2 gp = character.GlobalPosition;
			int cx = (int)System.Math.Floor(gp.X / 8f);
			int cy = (int)System.Math.Floor(gp.Y / 8f);
			return cx + "," + cy;
		}
		catch { return null; }
	}

	/// <summary>懒创建该角色的 6 个自建行 Label（ModCooldownOwnLine0..5），返回数组。</summary>
	private Label[] EnsureOwnLines(TowerDefenseCharacter character)
	{
		try
		{
			Label[] arr = new Label[MaxTotalLines];
			for (int i = 0; i < MaxTotalLines; i++)
			{
				string nm = OwnLineNamePrefix + i;
				Label lbl = character.GetNodeOrNull<Label>(nm);
				if (lbl == null || !GodotObject.IsInstanceValid(lbl))
				{
					lbl = new Label();
					lbl.Name = nm;
					lbl.ZIndex = 200;                  // 压在角色贴图之上
					lbl.MouseFilter = Control.MouseFilterEnum.Ignore;
					lbl.HorizontalAlignment = HorizontalAlignment.Center;
					lbl.VerticalAlignment = VerticalAlignment.Bottom;
					lbl.Size = new Vector2(160f, LineHeight);
					Font font = null;
					try { font = ResourceLoader.Load<Font>("res://Asset/Font/fzkt.ttf"); } catch { }
					if (font != null)
					{
						lbl.AddThemeFontOverride("font", font);
					}
					lbl.AddThemeFontSizeOverride("font_size", 14);
					lbl.AddThemeConstantOverride("outline_size", 5);
					lbl.AddThemeColorOverride("font_color", BusyColor);
					lbl.Visible = false;
					character.AddChild(lbl);
				}
				arr[i] = lbl;
			}
			return arr;
		}
		catch (Exception ex)
		{
			if (!_ownLineFaultReported)
			{
				_ownLineFaultReported = true;
				Warn("自建行创建失败（本条只报一次）：" + ex.Message);
			}
			return null;
		}
	}

	/// <summary>该角色无任何可显示数值 / 总开关关闭时：隐藏全部自建行。</summary>
	private void HideAllLines(TowerDefenseCharacter character)
	{
		try
		{
			for (int i = 0; i < MaxTotalLines; i++)
			{
				Label lbl = character.GetNodeOrNull<Label>(OwnLineNamePrefix + i);
				if (lbl != null && GodotObject.IsInstanceValid(lbl) && lbl.Visible)
				{
					lbl.Visible = false;
				}
			}
		}
		catch { }
	}

	// ---------------------------------------------------------------- 坑洞消失倒计时

	/// <summary>
	/// 坑洞类角色（TowerDefenseCrater 及其子类：CraterDayGround/CraterNG/CraterK/CraterImp/…）
	/// 的「消失倒计时」。
	///
	/// 机制（2026-09-26 从 PlantsVsZombies.dll 元数据定案，非推测）：
	///   · 运行时字段 dieDownTimer : Double（角色级，非组件）——递减中；
	///   · 总时长来自配置 TowerDefenseCraterConfig.dieDownTime : Double
	///     （实测：CraterDayGround=200s、CraterNG=30s）；
	///   · 归零后触发 DieDown()（塌陷消失，动画帧过滤 dieDownFliters=[CraterWhole, CraterHalf]）。
	/// 判据是"字段存不存在"（沿类型链找），不是角色名单——以后新增坑洞变体自动覆盖。
	/// </summary>
	private void TryCollectCraterInfo(TowerDefenseCharacter character,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		try
		{
			FieldInfo fi = GetCraterField(character.GetType());
			if (fi == null)
			{
				return;
			}
			object vRaw = fi.GetValue(character);
			if (vRaw == null)
			{
				return;
			}
			double v = Convert.ToDouble(vRaw);
			// ★ 方向定案（2026-09-26 日志实测）：dieDownTimer 是**从 0 递增的"已过时间"**
			//   （首见采样值 0.05~0.3s，而配置总时长 30~200s）——所以剩余 = 配置总时长 - 已过。
			double total = double.NaN;
			try
			{
				object cfg = character.config;
				if (cfg != null)
				{
					FieldInfo cfi = GetCraterConfField(cfg.GetType());
					if (cfi != null && cfi.GetValue(cfg) != null)
					{
						total = Convert.ToDouble(cfi.GetValue(cfg));
					}
				}
			}
			catch { }
			// 诊断：每个坑洞角色名首次打一条原始值
			string nm = SafeCharName(character);
			if (_craterReported.Add(nm ?? "?"))
			{
				Info("坑洞[" + (nm ?? "?") + "]：dieDownTimer(已过)=" + v.ToString("0.###")
					+ " 配置dieDownTime=" + (double.IsNaN(total) ? "?" : total.ToString("0.###")));
			}
			if (double.IsNaN(total) || total <= 0)
			{
				return;   // 总时长读不到就不显示（避免显示错误方向的数据）
			}
			double remain = total - v;
			if (remain <= 0)
			{
				return;   // 未开始 / 已塌陷完
			}
			if (CatOn(1) && lines.Count < MaxTotalLines)
			{
				AddTimer(lines, "消失 " + remain.ToString("0.0") + "s", BusyColor, total);
			}
		}
		catch { }
	}

	/// <summary>沿类型链找坑洞的运行时字段（结果按类型缓存，含"找不到"）。</summary>
	private FieldInfo GetCraterField(Type t)
	{
		FieldInfo fi;
		if (_craterFieldCache.TryGetValue(t, out fi))
		{
			return fi;
		}
		const BindingFlags F = BindingFlags.Instance | BindingFlags.Public
			| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		Type cur = t;
		while (cur != null && fi == null)
		{
			fi = cur.GetField("dieDownTimer", F);
			cur = cur.BaseType;
		}
		_craterFieldCache[t] = fi;
		return fi;
	}

	/// <summary>沿类型链找坑洞配置的 dieDownTime（结果按类型缓存）。</summary>
	private FieldInfo GetCraterConfField(Type t)
	{
		FieldInfo fi;
		if (_craterConfFieldCache.TryGetValue(t, out fi))
		{
			return fi;
		}
		const BindingFlags F = BindingFlags.Instance | BindingFlags.Public
			| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		Type cur = t;
		while (cur != null && fi == null)
		{
			fi = cur.GetField("dieDownTime", F);
			cur = cur.BaseType;
		}
		_craterConfFieldCache[t] = fi;
		return fi;
	}

	// ---------------------------------------------------------------- 处理器链

	/// <summary>
	/// 依次询问各数据源，返回第一个「当前有话可说」的显示内容。
	///
	/// 顺序即优先级（从上到下）：
	///   ① 加农炮装填      character.cannon   → "装填 12.4s" / "装填 就绪"
	///   ② 命名计时器      character.timer    → "倒计时 45.2s"（定时炸弹/核弹/岩浆坑…）
	///   ③ 土豆雷准备出土  character.potato   → "准备 8.3s"
	///   ④ 篮球剩余投抛    character.bowling  → "剩余 3 发"
	///   ⑤ 投石车剩弹      character.catapult → "剩弹 2 发"
	///
	/// 全部来自 PlantsVsZombies.dll 元数据 + 各 Definition.tres 实读（非推测）。
	/// v1.7.0 起改为**收集式**：命中的每个数值都追加一行（多 Label、颜色独立），
	/// 不再"命中即独占"。顺序即显示顺序（从上到下）。
	/// </summary>
	private void TryCollectInfo(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		if (!EnsureReflection())
		{
			return;
		}

		// ★★ v1.27.0（用户："僵尸豌豆小鬼 显示了 加速 100%"）：**僵尸一律不显示"加速/攻速/伤害/加成"**。
		//   原因：这套显示是给**植物被加成**用的（buff 的 timeScaleValue、猫窝攻速翻倍等）；
		//   僵尸的 `FireComponent.timeScale` / `AttackComponent.attackInterval` 是**配置里的设计值**
		//   （僵尸天生射得更快，如 2.0 = 比标称快一倍），拿它当"被加成"呈现就是误导。
		//   ⑨ 段的全部显示条件都加了本判据（`!isZombieBoost`），数据采集保留（诊断日志仍可用）。
		bool isZombieBoost = IsZombieCdHost(character, charName);

		// ⓪ 核弹磁力菇（TowerDefensePlantMagnetShroomDM）：收集铁器 → 核能充能 → 可发射。
		//   角色类字段（mdprobe 实读）：ironCount（已收集，属性 backing field）/
		//   ironPerFullCharge（充满所需）/ _isArmed（充能完成 = 可发射）。
		//   注意它同时挂加农炮——armed 时"可发射"取代加农炮的"装填 就绪"（语义重复），
		//   但"装填中"（发射后冷却）仍正常显示。
		bool armRole = false;
		try
		{
			FieldInfo fIron, fIronMax, fArmed;
			GetArmFields(character.GetType(), out fIron, out fIronMax, out fArmed);
			if (fIron != null && fIronMax != null)
			{
				armRole = true;
				int armIron = (fIron.GetValue(character) != null)
					? Convert.ToInt32(fIron.GetValue(character)) : 0;
				int armMax = (fIronMax.GetValue(character) != null)
					? Convert.ToInt32(fIronMax.GetValue(character)) : 0;
				bool armArmed = (fArmed != null) && (fArmed.GetValue(character) is bool ab) && ab;
				if (_armReported.Add(charName ?? "?"))
				{
					Info("核能[" + (charName ?? "?") + "]：铁器=" + armIron + "/" + armMax
						+ " 可发射(_isArmed)=" + armArmed);
				}
				if (CatOn(0) && armMax > 0 && lines.Count < MaxTotalLines)
				{
					if (armArmed)
					{
						AddLine(lines, "可发射", ReadyColor);
					}
					else
					{
						AddLine(lines, "充能 " + armIron + "/" + armMax, BusyColor);
					}
				}
			}
		}
		catch { }

		// ① 加农炮装填（v1.7.0：改为"追加行"——核弹磁力菇等同时有加农炮+其他数值，
		//   旧版"命中即独占返回"会吞掉后面的消化/计时器等行）
		try
		{
			CannonComponent cannon = GetRuntimeSafe<CannonComponent>(cm, CannonInstanceId);
			if (CatOn(0) && cannon != null && lines.Count < MaxTotalLines)
			{
				double remain;
				if (TryGetRemaining(cannon, out remain))
				{
					_dbgRunning++;
					AddTimer(lines, "装填 " + remain.ToString("0.0") + "s", BusyColor, CannonRestTotal(cannon));
				}
				else if (!armRole)
				{
					// 核弹磁力菇（armRole）的"就绪"由 ⓪ 段的"可发射"表达，这里不重复。
					// ★ v1.15.1：改用官方方法 `CannonComponent.CanFire()`（源码实现：
					//   `Alive && Lifecycle==Active && _runtimeInitialized && canFire && 父节点有效`
					//   且状态机已初始化）——比"读不到剩余时间就当就绪"更准确。
					bool canFire15 = false;
					try { canFire15 = cannon.CanFire(); } catch { }
					if (canFire15)
					{
						AddLine(lines, "装填 就绪", ReadyColor);
					}
				}
			}
		}
		catch { }

		// ② 命名计时器（CharacterTimerComponent）
		// ★★ 2026-09-26 探针定案：计时器三字段是**按计时器名字典化**的集合：
		//    timerRunning / timerWaitTime / timerCurrent : Dictionary<string, bool/double>
		//    当前值从 0 递增（=已过），剩余 = 时长 - 当前值（日志实测核对过）。
		// 遍历正在运行的项，每项一行（按剩余升序、最多 MaxTimerLines 行）。
		try
		{
			CharacterTimerComponent t = GetRuntimeSafe<CharacterTimerComponent>(cm, TimerInstanceId);
			if (t != null)
			{
				object runObj = _fTimerRun != null ? _fTimerRun.GetValue(t) : null;
				object waitObj = _fTimerWait != null ? _fTimerWait.GetValue(t) : null;
				object curObj = _fTimerCur != null ? _fTimerCur.GetValue(t) : null;
				System.Collections.IDictionary runDic = runObj as System.Collections.IDictionary;
				System.Collections.IDictionary waitDic = waitObj as System.Collections.IDictionary;
				System.Collections.IDictionary curDic = curObj as System.Collections.IDictionary;
				if (runDic != null && waitDic != null)
				{
					var running = new System.Collections.Generic.List<(string Key, double Rem, double Total)>();
					foreach (System.Collections.DictionaryEntry e in runDic)
					{
						string key = (e.Key != null) ? e.Key.ToString() : null;
						if (string.IsNullOrEmpty(key) || !waitDic.Contains(key))
						{
							continue;
						}
						// 疯狂海草的 "Open"（点击冷却）由 ⑧ 段专门显示为"点击 X.Xs / 可点击"，此处跳过
						if (key == "Open" && charName != null && charName.Contains("InsaniKelp"))
						{
							continue;
						}
						// ★ v1.25.0：磁力花盆的 "Scan"（0.2s 轮询计时器）**不显示** ——
						//   它是 `TowerDefensePlantMagnetPot.BatchUpdate` 用来每 0.2s 扫同格磁力系植物的
						//   内部心跳（`_timerComponent.Run("Scan", 0.2)`），不是玩家可感知的冷却。
						//   不排除会显示成一行永远在 0.0~0.2s 之间跳的「Scan 0.1s」噪音。
						//   它的真正数值（消化倒计时）由 ②.8b 用角色字段单独显示。
						//   判据双通道（类型名 or config.name）——`Scan` 这个键全库只有它用（已核对）。
						if (key == "Scan" && IsMagnetPot(character, charName))
						{
							continue;
						}
						bool on = (e.Value is bool bv) && bv;
						double w = Convert.ToDouble(waitDic[key]);
						double c = (curDic != null && curDic.Contains(key))
							? Convert.ToDouble(curDic[key]) : 0.0;
						double rem = w - c;
						if (rem < 0) { rem = 0; }
						// 诊断：每个「角色|键」首次出现时打一条原始值
						if (_timerKeysReported.Add((charName ?? "?") + "|" + key))
						{
							Info("计时器项[" + (charName ?? "?") + "/" + key + "]：运行中=" + on
								+ " 时长=" + w.ToString("0.###") + " 当前值=" + c.ToString("0.###")
								+ " 剩余(w-c)=" + rem.ToString("0.###"));
						}
						if (on && rem > 0)
						{
							running.Add((key, rem, w));
						}
					}
					int timerAdded = 0;
					running.Sort((a2, b2) => a2.Rem.CompareTo(b2.Rem));
					// v1.13.0：计时器按键分流——障碍物（坑洞/墓碑/炸弹核弹/大火）→"障碍物消失"(1)；
					//   Spawn 键 →"生成计时"(3)；其余 →"角色计时器其他CD"(4)。
					bool isObs13 = IsObstacleCharacter(character);
					for (int i = 0; i < running.Count
						&& timerAdded < MaxTimerLines && lines.Count < MaxTotalLines; i++)
					{
						int catT = isObs13 ? 1
							: ((running[i].Key == "Spawn") ? 3 : 4);
						if (!CatOn(catT))
						{
							continue;
						}
						AddTimer(lines, TimerLabel(running[i].Key) + " "
							+ running[i].Rem.ToString("0.0") + "s", BusyColor, running[i].Total);
						timerAdded++;
					}
				}
			}
			else if (charName != null && TimerCandidates.Contains(charName)
				&& _timerMissingReported.Add(charName))
			{
				// 已知候选角色上场、但按 character.timer 取不到组件 —— 定案 InstanceId 是否逐角色一致
				Info("候选计时器角色[" + charName + "]：GetRuntime(character.timer) 返回 null，"
					+ "组件取不到（请核对该角色的 ComponentSet 里计时器的 InstanceId）。");
			}
		}
		catch (Exception exTimer)
		{
			if (!_timerFaultReported)
			{
				_timerFaultReported = true;
				Warn("计时器分支异常（本条只报一次，已吞）：" + exTimer.Message);
			}
		}

		// ②.5 咀嚼（ChomperComponent，大嘴花系：普通/僵尸/蒜香/花盆/尖刺/爆破/鲨鱼都挂它）
		try
		{
			ChomperComponent ch = GetRuntimeSafe<ChomperComponent>(cm, ChomperInstanceId);
			if (ch != null && _fChompChew != null)
			{
				bool chewing = (_fChompChew.GetValue(ch) is bool cb2) && cb2;
				if (chewing)
				{
					double ct = (_fChompTime != null && _fChompTime.GetValue(ch) != null)
						? Convert.ToDouble(_fChompTime.GetValue(ch)) : 0.0;
					double curC = (_fChompCur != null && _fChompCur.GetValue(ch) != null)
						? Convert.ToDouble(_fChompCur.GetValue(ch)) : 0.0;
					double ctm = (_fChompTimer != null && _fChompTimer.GetValue(ch) != null)
						? Convert.ToDouble(_fChompTimer.GetValue(ch)) : 0.0;
					// ★ 方向/字段定案（2026-09-26 日志实测）：
					//   currentChewTime **恒等于 chewTime**（10/30/40 的快照，不是进度！）
					//   ——用它算剩余恒为 0（v1.5.0 显示 0 的根因）；
					//   chewTimer 才是真正的「已嚼时间」（首见采样 0.07~0.23s，从 0 递增）。
					//   剩余 = chewTime - chewTimer。
					double remC = ct - ctm;
					if (remC < 0) { remC = 0; }
					if (ct > 0 && remC > ct) { remC = ct; }
					// 诊断：每个角色名首次「真的在咀嚼」时打一条原始值
					if (_chewReported.Add(charName ?? "?"))
					{
						Info("咀嚼[" + (charName ?? "?") + "]：isChew=True 时长(chewTime)="
							+ ct.ToString("0.###") + " 已嚼(chewTimer)=" + ctm.ToString("0.###")
							+ " currentChewTime(快照)=" + curC.ToString("0.###")
							+ " → 采用显示剩余=" + remC.ToString("0.###"));
					}
					if (CatOn(7) && ct > 0 && lines.Count < MaxTotalLines)
					{
						AddTimer(lines, "咀嚼 " + remC.ToString("0.0") + "s", BusyColor, ct);
					}
				}
			}
		}
		catch { }

		// ②.6 长大（GrowUpComponent）——阳光菇系/阳光豆/双子阳光菇/VIP坚果/小鬼僵尸 等 9 个角色。
		//   growUpTime 是**数组**（各阶段时长，实测共享定义 [60.0]）；growUpReach=已到阶段索引；
		//   timer 从 0 递增（同 dieDownTimer/chewTimer 家族）⇒ 本阶段剩余 = growUpTime[reach] − timer。
		try
		{
			GrowUpComponent gu = GetRuntimeSafe<GrowUpComponent>(cm, GrowUpInstanceId);
			if (gu != null && _fGrowTimer != null && _fGrowTimes != null)
			{
				int reach = 0;
				if (_fGrowReach != null && _fGrowReach.GetValue(gu) != null)
				{
					reach = Convert.ToInt32(_fGrowReach.GetValue(gu));
				}
				double total = 0;
				int stages = 0;
				// ★ 读取通道三次定案合订（2026-09-26）：
				//   ① v1.6.0 的 `is System.Array` ——Godot 数组不是 System.Array，恒 false；
				//   ② v1.7.1~4 的 `as Godot.Collections.Array` ——**Array<T> 的基类是 Object、
				//      与非泛型 Array 无继承关系**（GodotSharp 元数据实锤），恒 null；
				//   ③ 本版：统一走 TryReadFloatArray（泛型 as → IList<float> → IEnumerable），
				//      组件字段优先、空则回退 **ComponentDefinition**（基类属性名）上的同名数组。
				object timesObj = _fGrowTimes.GetValue(gu);
				System.Collections.Generic.List<double> times = null;
				string timesSrc = "组件";
				if (!TryReadFloatArray(timesObj, out times))
				{
					var note = new System.Text.StringBuilder();
					try
					{
						PropertyInfo pDef = typeof(GrowUpComponent).GetProperty("ComponentDefinition",
							BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
						if (pDef == null)
						{
							note.Append("ComponentDefinition属性=null;");
							pDef = typeof(GrowUpComponent).GetProperty("Definition",
								BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
						}
						object defObj = pDef != null ? pDef.GetValue(gu) : null;
						if (defObj == null)
						{
							note.Append("定义对象=null;");
						}
						else
						{
							object defTimes = null;
							PropertyInfo pTimes = defObj.GetType().GetProperty("growUpTime",
								BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
							if (pTimes != null)
							{
								defTimes = pTimes.GetValue(defObj);
							}
							if (defTimes == null)
							{
								FieldInfo fDefTimes = defObj.GetType().GetField(
									"<growUpTime>k__BackingField",
									BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
								if (fDefTimes != null)
								{
									defTimes = fDefTimes.GetValue(defObj);
								}
							}
							if (TryReadFloatArray(defTimes, out times))
							{
								timesSrc = "定义";
							}
							else
							{
								note.Append("定义数组读取失败=")
									.Append(defTimes == null ? "null" : defTimes.GetType().Name)
									.Append(';');
							}
						}
					}
					catch (Exception exd)
					{
						note.Append("异常:").Append(exd.Message).Append(';');
					}
					if (times == null)
					{
						timesSrc = "组件(回退失败:" + note + ")";
					}
				}
				if (times != null && times.Count > 0)
				{
					stages = times.Count;
					int idx = reach;
					if (idx < 0) { idx = 0; }
					if (idx >= stages) { idx = stages - 1; }
					total = times[idx];
				}
				double t = (_fGrowTimer.GetValue(gu) != null)
					? Convert.ToDouble(_fGrowTimer.GetValue(gu)) : 0.0;
				bool growing = (stages > 0) && (reach < stages) && (total > 0);
				double remG = total - t;
				if (remG < 0) { remG = 0; }
				// 诊断：首次遇到带该组件的角色就打（不再限定 growing——便于暴露字段/类型问题）
				if (_growReported.Add(charName ?? "?"))
				{
					Info("长大[" + (charName ?? "?") + "]：timer=" + t.ToString("0.###")
						+ " 本阶段时长=" + total.ToString("0.###")
						+ " 阶段=" + reach + "/" + stages
						+ " 数据源=" + timesSrc
						+ " 数组类型=" + (timesObj != null ? timesObj.GetType().FullName : "null")
						+ " → growing=" + growing);
				}
				if (CatOn(5) && growing && remG > 0 && lines.Count < MaxTotalLines)
				{
					AddTimer(lines, "长大 " + remG.ToString("0.0") + "s", BusyColor, total);
				}
			}
		}
		catch { }

		// ②.7 周期区域事件（PeriodicAreaEventComponent）——冰坚果（staticTime=0.5s 循环）、伞火把。
		//   周期剩余 = staticTime − timer（timer 从 0 递增到 staticTime 触发一轮）。
		try
		{
			PeriodicAreaEventComponent pa
				= GetRuntimeSafe<PeriodicAreaEventComponent>(cm, PeriodicInstanceId);
			if (pa != null && _fPerStaticTime != null && _fPerTimer != null)
			{
				double st = (_fPerStaticTime.GetValue(pa) != null)
					? Convert.ToDouble(_fPerStaticTime.GetValue(pa)) : 0.0;
				double t = (_fPerTimer.GetValue(pa) != null)
					? Convert.ToDouble(_fPerTimer.GetValue(pa)) : 0.0;
				double remP = st - t;
				if (remP < 0) { remP = 0; }
				if (st > 0 && _perReported.Add(charName ?? "?"))
				{
					Info("周期[" + (charName ?? "?") + "]：timer(已过)=" + t.ToString("0.###")
						+ " 周期时长(staticTime)=" + st.ToString("0.###")
						+ " → 下次触发剩余=" + remP.ToString("0.###"));
				}
				if (EnablePeriodEvent && st > 0 && remP > 0 && lines.Count < MaxTotalLines)
				{
					AddTimer(lines, "触发 " + remP.ToString("0.0") + "s", BusyColor, st);
				}
			}
		}
		catch { }

		// ②.8 磁力消化（MagnetComponent）——磁力菇系 9 个（含磁力坚果/南瓜/炸弹/地雷/道具磁铁）。
		//   只在「吸到了目标护甲正在消化」期间显示（_breakDownArmor 非 null 或计时已走）。
		try
		{
			MagnetComponent mg = GetRuntimeSafe<MagnetComponent>(cm, MagnetInstanceId);
			if (mg != null && _fMagBreakTotal != null && _fMagBreakTimer != null)
			{
				double bt = (_fMagBreakTotal.GetValue(mg) != null)
					? Convert.ToDouble(_fMagBreakTotal.GetValue(mg)) : 0.0;
				double t = (_fMagBreakTimer.GetValue(mg) != null)
					? Convert.ToDouble(_fMagBreakTimer.GetValue(mg)) : 0.0;
				bool busy = t > 0;
				if (!busy && _fMagArmor != null)
				{
					try { busy = _fMagArmor.GetValue(mg) != null; } catch { }
				}
				// ★ 方向定案（2026-09-26 日志实测）：breakDownTimer 是**从 breakDownTime 递减的"剩余"**
				//   （首采 14.667 / 总时长 15——接近满值起算；与加农炮 _restTimerRemaining 同族）。
				//   v1.6.0 误按"已过"算 bt−t 导致显示正向递增；本版直接用它。
				double remM = t;
				if (remM < 0) { remM = 0; }
				if (bt > 0 && remM > bt) { remM = bt; }
				if (busy && _magReported.Add(charName ?? "?"))
				{
					Info("消化[" + (charName ?? "?") + "]：breakDownTimer(剩余)=" + t.ToString("0.###")
						+ " 消化总时长(breakDownTime)=" + bt.ToString("0.###"));
				}
				if (CatOn(7) && bt > 0 && remM > 0 && busy && lines.Count < MaxTotalLines)
				{
					AddTimer(lines, "消化 " + remM.ToString("0.0") + "s", BusyColor, bt);
				}
			}
		}
		catch { }

		// ②.8b 磁力花盆（TowerDefensePlantMagnetPot）的「消化」倒计时
		//   —— 这是**角色类上的字段，不是组件**，所以上面 ②.8 的 MagnetComponent 通道永远读不到它。
		//
		//   ── 机制（解包源码 `HybridPark/MagnetPot/Scene/TowerDefensePlantMagnetPot.cs` 定案）──
		//     · `private bool _digesting`            是否正在消化
		//     · `private double _digestTimer`        剩余消化秒数（`_digestTimer -= delta * timeScale`）
		//     · `public const double DigestTime = 20.0`   单次消化总时长（且 `StartDigest()` 里硬写
		//       `_digestTimer = 20.0`——**不是**从 const 取的，所以总时长按字段实读、不用常量兜死）
		//     · 触发：它每 0.2s 扫同格同阵营的磁力系植物，一旦对方 `breakDownArmor` 有效，
		//       就调 `BreakDownOver()` 帮对方结束吸附，然后自己 `StartDigest()` 开始 20s 消化。
		//     · 组件集只有 SlotComponent + CharacterTimerComponent（`Scan` 0.2s 轮询），
		//       **没有 MagnetComponent** ⇒ 与磁力菇系（②.8）是两个独立机制，必须分开认。
		//   ── 显示口径 ──
		//     与磁力菇系的 `消化 X.Xs` 完全对齐（同词、同色、同分类 CatOn(7) 战斗辅助），
		//     只是数据源换成角色字段：`_digesting == true` 时显示 `_digestTimer`，结束后自动消失。
		//     总时长写 20（&gt;4.9s）⇒ 开启「只显示 ≥5 秒」也不会被误滤掉。
		try
		{
			FieldInfo fDigesting, fDigestTimer;
			GetDigestFields(character.GetType(), out fDigesting, out fDigestTimer);
			if (fDigesting != null && fDigestTimer != null)
			{
				bool digesting = (fDigesting.GetValue(character) is bool dgb) && dgb;
				double dgr = (fDigestTimer.GetValue(character) != null)
					? Convert.ToDouble(fDigestTimer.GetValue(character)) : 0.0;
				if (dgr < 0) { dgr = 0; }
				if (digesting && _digestReported.Add(charName ?? "?"))
				{
					Info("消化[" + (charName ?? "?") + "]（角色级字段）：_digesting=" + digesting
						+ " _digestTimer(剩余)=" + dgr.ToString("0.###")
						+ " DigestTime(常量)=" + ReadDigestConst(character.GetType()).ToString("0.###"));
				}
				if (CatOn(7) && digesting && dgr > 0 && lines.Count < MaxTotalLines)
				{
					double total = ReadDigestConst(character.GetType());
					if (total <= 0) { total = dgr; }
					AddTimer(lines, "消化 " + dgr.ToString("0.0") + "s", BusyColor, total);
				}
			}
		}
		catch { }

		// ②.10 蓄能咖啡豆（TowerDefensePlantSunShroomCharge）——"每 _produceInterval 秒充能等级+1"。
		//   机制在**角色类**上：level（当前等级）/ _produceInterval（充能间隔，30s）/ _produceComponent；
		//   产出组件被角色脚本当计时器用。命中时替代产出分支（否则会重复显示一行"阳光"）。
		bool chargeHandled = false;
		try
		{
			FieldInfo fLevel, fInterval, fProdComp, fMaxLevel;
			GetChargeFields(character.GetType(),
				out fLevel, out fInterval, out fProdComp, out fMaxLevel);
			if (fLevel != null && fInterval != null && fProdComp != null)
			{
				double interval = (fInterval.GetValue(character) != null)
					? Convert.ToDouble(fInterval.GetValue(character)) : 0.0;
				int lv = (fLevel.GetValue(character) != null)
					? Convert.ToInt32(fLevel.GetValue(character)) : 0;
				int lvMax = (fMaxLevel != null && fMaxLevel.GetValue(character) != null)
					? Convert.ToInt32(fMaxLevel.GetValue(character)) : 0;
				ProduceComponent pcC = GetRuntimeSafe<ProduceComponent>(cm, ProduceInstanceId);
				double tC = 0.0;
				if (pcC != null && _fProdTimer != null && _fProdTimer.GetValue(pcC) != null)
				{
					tC = Convert.ToDouble(_fProdTimer.GetValue(pcC));
				}
				double remC = interval - tC;
				if (remC < 0) { remC = 0; }
				// ★ 只要三特征命中（认出蓄能类角色）就由本分支**无条件接管**——
				//   即使 interval 暂时读到 0 也绝不退回产出分支：它的 ProduceComponent 是被
				//   角色脚本挪用作"充能计时"的，**不产阳光**——退回会显示错误的"阳光"字样
				//   （用户曾观察到"显示生产"的根因）。
				chargeHandled = true;
				if (_chargeReported.Add(charName ?? "?"))
				{
					Info("蓄能[" + (charName ?? "?") + "]：等级=" + lv + "/" + lvMax
						+ " 充能间隔(_produceInterval)=" + interval.ToString("0.###")
						+ " 组件timer=" + tC.ToString("0.###")
						+ " → 剩余=" + remC.ToString("0.###"));
				}
				if (CatOn(5) && interval > 0 && remC > 0 && lines.Count < MaxTotalLines)
				{
					// v1.8.1：带上充能等级（用户要的"等级显示"）
					AddTimer(lines, "充能" + lv + " " + remC.ToString("0.0") + "s", BusyColor, interval);
				}
			}
			else
			{
				// —— 第二套特征：**蓄能咖啡豆（EnergyBean = TowerDefensePlantEnergyBean）** ——
				//   字段（mdprobe 实读）：_chargeLevel（当前等级）/ ChargeInterval（充能间隔 30）/
				//   _produce（产出口组件）/ _chargeTimer（充能计时）/ MaxChargeLevel（上限5）。
				//   机制：每 ChargeInterval 秒充能等级+1、点击释放加速（ReleaseDuration 15s）。
				//   ★ 用户三次反馈的"蓄能咖啡豆不产阳光、却显示生产"就是它——旧识别套
				//   （level/_produceInterval）匹配的是另一个角色（SunShroomCharge），从未认出它，
				//   于是它一直掉进产出分支显示"阳光"。本套认对它后显示"充能 X.Xs"并接管。
				FieldInfo fCL, fCI, fCP, fCT;
				GetEnergyBeanChargeFields(character.GetType(), out fCL, out fCI, out fCP, out fCT);
				// 识别失败诊断（每角色一次，v1.8.1 降噪：只对该挂产出口组件的角色打）：
				// 把四个字段的找到情况打进日志，静默失败不再发生
				if ((fCL == null || fCI == null || fCP == null)
					&& _chargeProbeReported.Add(charName ?? "?")
					&& ComponentListHasType(cm, "ProduceComponent"))
				{
					Info("蓄能识别失败[" + (charName ?? "?") + "]：类型=" + character.GetType().Name
						+ " _chargeLevel=" + (fCL != null) + " ChargeInterval=" + (fCI != null)
						+ " _produce=" + (fCP != null) + " _chargeTimer=" + (fCT != null));
				}
				if (fCL != null && fCI != null && fCP != null)
				{
					double interval2 = (fCI.GetValue(character) != null)
						? Convert.ToDouble(fCI.GetValue(character)) : 0.0;
					int lv2 = (fCL.GetValue(character) != null)
						? Convert.ToInt32(fCL.GetValue(character)) : 0;
					double t2 = (fCT != null && fCT.GetValue(character) != null)
						? Convert.ToDouble(fCT.GetValue(character)) : 0.0;
					double rem2 = interval2 - t2;
					if (rem2 < 0) { rem2 = 0; }
					chargeHandled = true;   // 无条件接管，绝不退回产出分支
					if (_chargeReported.Add(charName ?? "?"))
					{
						Info("蓄能[" + (charName ?? "?") + "]（EnergyBean系）：等级=" + lv2
							+ " 充能间隔(ChargeInterval)=" + interval2.ToString("0.###")
							+ " 充能计时(_chargeTimer)=" + t2.ToString("0.###")
							+ " → 剩余=" + rem2.ToString("0.###"));
					}
					if (CatOn(5) && interval2 > 0 && rem2 > 0 && lines.Count < MaxTotalLines)
					{
						// v1.8.1：带上充能等级（"充能0 29.7s" = 等级0、距下一级 29.7s）
						AddTimer(lines, "充能" + lv2 + " " + rem2.ToString("0.0") + "s", BusyColor, interval2);
					}
				}
			}
		}
		catch { }

		// ②.9 阳光/金币/卡包产出（ProduceComponent）——29 个产出定义共用 character.produce。
		//   剩余 = 有效间隔 − timer（timer 从 0 递增，产出瞬间归零循环）。
		//   有效间隔优先读 _effectiveProduceInterval（受 buff/等级影响），退化用 _produceInterval。
		//   显示词由 produceType 决定：Coin→金币、Packet→卡包、其余（Sun/JalaSun/…）→阳光。
		//
		// ★★★ v1.19.1（用户要求）：**我是僵尸 / 我是僵尸大冒险 下不显示这条**。
		//   原因（`ProduceComponent.PhysicsProcessValidated` 的分支）：
		//       if (parent is TowerDefensePlant && _IZMMode)
		//           ProcessHealthProduction(physicsFrame);   // ← 掉血产出，**根本不走 timer**
		//       else
		//           ProcessTimedProduction(...);             // ← 只有这条才用 timer
		//   ⇒ 在 IZM 系里 `timer` 一直是 0、"间隔 − timer" 会显示成一个**假的满额倒计时**
		//     （看着像"还要等 25 秒才产阳光"，其实永远不产）。
		//   ⇒ 该模式下这株植物改由 ②.10 的「脑光/阳光 剩 N/M 次」接管，本行必须让位。
		//
		//   ⚠️ **充能等级不受影响**：充能（充能阳光菇 / 蓄能咖啡豆）在上面的 ②.8
		//     分支里已经 `chargeHandled = true`，而本块开头就是 `!chargeHandled`
		//     ⇒ 充能系**结构上就不可能**走到这里，等级行（"充能N X.Xs"）照常显示。
		//   ⚠️ 按用户要求**不加开关**（这是"不生产就不该显示时间"的语义修正，不是偏好）。
		try
		{
			ProduceComponent pc = GetRuntimeSafe<ProduceComponent>(cm, ProduceInstanceId);
			// ★ v1.30.1：组件未激活（定义里 `InitiallyAlive=false`，如棱镜向日葵）时，
			//   组件级 PhysicsProcess 直接被 `base.Alive` 拦掉 ⇒ timer 永不推进，
			//   "间隔 − timer" 是假倒计时（会永久卡在 3~6s）。与图鉴预览角色的同类修正同口径：不显示。
			if (pc != null && _fProdTimer != null && !chargeHandled && !IsHealthProduceComponent(pc)
				&& pc.Alive)
			{
				double interval = 0;
				if (_fProdEffInterval != null && _fProdEffInterval.GetValue(pc) != null)
				{
					interval = Convert.ToDouble(_fProdEffInterval.GetValue(pc));
				}
				if (interval <= 0 && _fProdInterval != null && _fProdInterval.GetValue(pc) != null)
				{
					interval = Convert.ToDouble(_fProdInterval.GetValue(pc));
				}
				double t = (_fProdTimer.GetValue(pc) != null)
					? Convert.ToDouble(_fProdTimer.GetValue(pc)) : 0.0;
				double remS = interval - t;
				if (remS < 0) { remS = 0; }
				string prodTypeStr = "";
				string label = "阳光";
				try
				{
					// 0.35 兼容：produceType 是自动属性（旧代码只反射 <produceType>k__BackingField）；
					// ReadMember 优先缓存字段，取不到则走公开属性 getter。
					prodTypeStr = (ReadMember(pc, _fProdType, "produceType") as string) ?? "";
					if (prodTypeStr.IndexOf("Brain", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						label = "脑光";     // 0.34：僵尸向日葵等的 BrainSun
					}
					else if (prodTypeStr.IndexOf("Coin", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						label = "金币";
					}
					else if (prodTypeStr.IndexOf("Packet", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						label = "卡包";
					}
				}
				catch { }
				if (interval > 0 && _prodReported.Add(charName ?? "?"))
				{
					Info("产出[" + (charName ?? "?") + "]：timer(已过)=" + t.ToString("0.###")
						+ " 有效间隔=" + interval.ToString("0.###")
						+ " produceType=\"" + prodTypeStr + "\""
						+ " → 显示 " + label + " " + remS.ToString("0.###") + "s");
				}
				if (CatOn(6) && interval > 0 && remS > 0 && lines.Count < MaxTotalLines)
				{
					AddTimer(lines, label + " " + remS.ToString("0.0") + "s", BusyColor, interval);
				}
			}
		}
		catch { }

		// ②.9b 魅惑僵尸的「生成阳光」CD（v1.21.0，用户 2026-10-11 需求）
		//
		// ── 机制（读源码得到的硬事实）─────────────────────────────────
		// 僵尸吃下「阳光魅惑菇」（PlantHypnoShroomSun）后，角色被附加 Hypnoses buff
		// （TowerDefenseCharacterBuffHypnoses.Enter → SetupSunProduce），它会挂一个
		// **runtime ProduceComponent**，InstanceId = "buff.hypnoses.produce"（不是
		// "character.produce" ⇒ 上面 ②.9 的通道读不到它）。
		// 字段：produceType = "BrainSun"（魅惑僵尸产的是脑阳光）/ "Sun"，
		//       produceInterval = 5.0（阳光魅惑菇设定），timer 同普通产出组件。
		// ⇒ 本分支专读这个 runtime 组件：显示「魅惑阳光 X.Xs」。
		try
		{
			ProduceComponent pcH = GetRuntimeSafe<ProduceComponent>(cm, "buff.hypnoses.produce");
			if (pcH != null && _fProdTimer != null && _fProdTimer.GetValue(pcH) != null)
			{
				double intervalH = 0;
				if (_fProdEffInterval != null && _fProdEffInterval.GetValue(pcH) != null)
				{
					intervalH = Convert.ToDouble(_fProdEffInterval.GetValue(pcH));
				}
				if (intervalH <= 0 && _fProdInterval != null && _fProdInterval.GetValue(pcH) != null)
				{
					intervalH = Convert.ToDouble(_fProdInterval.GetValue(pcH));
				}
				double tH = (_fProdTimer.GetValue(pcH) != null)
					? Convert.ToDouble(_fProdTimer.GetValue(pcH)) : 0.0;
				double remH = intervalH - tH;
				if (remH < 0) { remH = 0; }
				string prodH = "";
				try { prodH = (ReadMember(pcH, _fProdType, "produceType") as string) ?? ""; } catch { }
				string labelH = prodH.IndexOf("Brain", StringComparison.OrdinalIgnoreCase) >= 0 ? "魅惑阳光" : "魅惑阳光";
				if (intervalH > 0 && _prodReported.Add("HYP|" + (charName ?? "?")))
				{
					Info("魅惑产出[" + (charName ?? "?") + "]：interval=" + intervalH.ToString("0.###")
						+ " type=" + prodH + " → 剩余 " + remH.ToString("0.###") + "s");
				}
				if (CatOn(6) && intervalH > 0 && remH > 0 && lines.Count < MaxTotalLines)
				{
					AddTimer(lines, labelH + " " + remH.ToString("0.0") + "s", BusyColor, intervalH);
				}
			}
		}
		catch { }

		// ②.9c 魅惑补丁（PlantHypnoPatch，用户称"魅惑菇王"）——生成僵尸 CD + 剩余可啃次数
		//
		// ── 机制（TowerDefensePlantHypnoPatch.cs 实读）──────────────────
		// · 被僵尸啃（AttackDeal type=="Eat"）→ 僵尸被魅惑，public int eatTime++
		//   eatTime >= 3 时 Destroy ⇒ **最多被啃 3 次**，剩余 = 3 - eatTime
		// · IdleProcessing 里 spawnTimer += delta*timeScale，>= 30.0 时用
		//   spawnPacket（历史被啃僵尸中血量最高那只的卡）生成魅惑僵尸，然后清零
		//   ⇒ 生成 CD 固定 30s，spawnTimer = 已过秒数
		// · 三态外观（eatTime 0/1/2 换贴图）⇒ 用户看到"越啃越破"
		// 显示两行：「生成僵尸 X.Xs」（青蓝）+「可啃 N 次」（绿）。
		try
		{
			if (charName != null && charName.Contains("HypnoPatch"))
			{
				const BindingFlags F = BindingFlags.Instance | BindingFlags.Public
					| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
				Type hpType = character.GetType();
				FieldInfo fEat = hpType.GetField("eatTime", F);
				FieldInfo fSpawnTimer = hpType.GetField("spawnTimer", F);
				if (fEat != null && fSpawnTimer != null)
				{
					int eat = Convert.ToInt32(fEat.GetValue(character));
					double spawnPassed = Convert.ToDouble(fSpawnTimer.GetValue(character));
					const double SpawnInterval = 30.0;
					double remSpawn = SpawnInterval - spawnPassed;
					if (remSpawn < 0) { remSpawn = 0; }
					int remainEats = 3 - eat;
					if (remainEats < 0) { remainEats = 0; }
					if (_spawnReported.Add("HPATCH|" + charName))
					{
						Info("魅惑补丁[" + charName + "]：spawnTimer=" + spawnPassed.ToString("0.###")
							+ "/30 eatTime=" + eat + " → 生成剩余 " + remSpawn.ToString("0.###") + "s，可啃 " + remainEats + " 次");
					}
					if (eat <= 0)
					{
						// 一次都没被啃：还不会生成僵尸（生成条件 eatTime > 0）⇒ 只显示可啃次数
						if (lines.Count < MaxTotalLines)
						{
							AddLine(lines, "可啃 " + remainEats + " 次", ReadyColor);
						}
					}
					else
					{
						if (remSpawn > 0 && lines.Count < MaxTotalLines)
						{
							AddTimer(lines, "生成僵尸 " + remSpawn.ToString("0.0") + "s", BusyColor, SpawnInterval);
						}
						if (lines.Count < MaxTotalLines)
						{
							AddLine(lines, "可啃 " + remainEats + " 次", ReadyColor);
						}
					}
				}
			}
		}
		catch (Exception exHp) { Warn("魅惑补丁分支异常：" + exHp.Message); }

		// ②.10 IZM「血量产出」剩余触发次数（v1.18.0 新增，用户 2026-10-01 需求）
		//
		// ── 机制（读源码得到的硬事实，非推测）─────────────────────────────
		// `ProduceComponent.PhysicsProcessValidated`：
		//     if (parent is TowerDefensePlant && _IZMMode)
		//         ProcessHealthProduction(physicsFrame);   // ← 血量产出走这条
		//     else
		//         ProcessTimedProduction(...);             // ← 平时走"计时产出"
		//
		// `ProduceComponent.ProcessHealthProduction`：
		//     while (parent.instance.hitpoints <= hpNext && hpNextInterval > 0f && num < num2)
		//     {
		//         hpNext -= hpNextInterval;                 // ← 游标单向递减
		//         ProduceAtConfiguredPositions(num, emitEvent: true, physicsFrame);
		//         num++;
		//     }
		//
		// `ProduceComponent.InitializeHealthProductionState`：
		//     hpNextInterval = hitpoints / healthProductionSegments;   // 每段血量
		//     hpNext         = hitpoints - hpNextInterval;             // 初始游标（满血）→ 段数恒为 0
		//
		// ⇒ **触发次数由"掉血跨过阈值"驱动，与时间无关**；
		//   `maxCatchUpProductions`（默认 1）只限制**单帧内**的追赶上限，不限制总次数。
		//   `num` 就是本次产出的数量（向日葵系 = 阳光/脑光数量）。
		//
		//   ⇒ **总可触发次数 = healthProductionSegments**（= 定义里的"生命分段"，
		//      ModEditor 面板：「IZM 血量生产 · 植物每跨过一个生命阈值生产」，
		//      注释亦为「一次伤害跨越多段时受追赶上限限制」）。
		//   ⇒ **剩余次数 = segments − 已消耗段数**。
		//
		// ── 触发条件为什么**不能**只看"当前是不是 IZM 关卡"────────────────
		// `ProduceComponent` 初始化时：
		//     isBaseIZM = instance.IsIZMMode() || instance.IsIZM2Mode();
		//     if (isBaseIZM) _IZMMode = true;
		//     _IZMMode = definition?._IZMMode ?? false;      // ← 定义里的值也会置 true
		// 而**全库只有一个定义**写了 `_IZMMode = true`：
		//     Definitions/DisguiserSunFlowerProduceComponentDefinition.tres  →  _IZMMode = true
		// ⇒ **伪装向日葵在任何模式下都走血量产出**（它出现在第 8 章、杂交乐园、挑战等非 IZM 关卡）。
		//   ⇒ 判据必须是「**本关卡是 IZM 系** 或 **该组件自己 `_IZMMode`**」，
		//     否则伪装向日葵在非 IZM 关卡里会漏显示（这是本版修正的第二个坑）。
		//
		// ── 治疗会不会增加次数？（用户特别要求核查）────────────────────────
		// **不会。** `TowerDefenseCharacterInstance.Health(double num)` 只做：
		//     hitpoints += num;
		//     RefreshDamagePoint();          // 仅刷新"受伤点"贴图
		// 全程**不碰 `hpNext` / `hpNextInterval`**。而 `hpNext` 只在 `ProcessHealthProduction`
		// 里递减、在 `InitializeHealthProductionState`（组件初始化）里按**满血**重置。
		// ⇒ 治疗既不恢复阈值、也不重置游标，**不会多出任何一次触发**。
		//   本 Mod 的"剩余次数"因此是**不会因治疗而回涨**的（见 _prodConsumedMax 的注释）。
		try
		{
			if (_fProdHpNext != null && _fProdHpNextInterval != null)
			{
				ProduceComponent pcIzm = GetRuntimeSafe<ProduceComponent>(cm, ProduceInstanceId);
				if (pcIzm != null && IsHealthProduceComponent(pcIzm))
				{
					object hpNextObj = _fProdHpNext.GetValue(pcIzm);
					if (hpNextObj != null)
					{
						float hpNext = ToFloat(hpNextObj);
						float step = 0f;
						if (_fProdHpNextInterval.GetValue(pcIzm) != null)
						{
							step = ToFloat(_fProdHpNextInterval.GetValue(pcIzm));
						}
						// 总次数 = 定义里的 healthProductionSegments（默认 6）
						int segments = 6;
						try
						{
							ProduceComponentDefinition def = null;
							try
							{
								PropertyInfo pd = typeof(ProduceComponent).GetProperty(
									"ComponentDefinition",
									BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
								if (pd != null)
								{
									def = pd.GetValue(pcIzm) as ProduceComponentDefinition;
								}
							}
							catch { }
							if (def != null && def.healthProductionSegments > 0)
							{
								segments = def.healthProductionSegments;
							}
						}
						catch { }
						// hpNextInterval = 满血 / segments ⇒ 满血 = step * segments
						double hpMax = (double)step * segments;

						// 防御：异常配置（步长为 0 或段数非正）⇒ 不显示，但**不能 return**，
						// 否则会跳过本函数后面所有其他信息的收集。
						if (step > 0.0001f && segments > 0)
						{
						// ★ v1.19.2：已触发次数必须**减 1**（用户反馈"显示的不是最大值，而是最大−1"）。
						//   初始 `hpNext = 满血 − 一段`（InitializeHealthProductionState），
						//   此时 `(满血 − hpNext)/段长 = 1`，但"已触发"应为 **0**。
						//   ⇒ 统一走 ConsumedSegments（内部已 −1）。
						int consumed = ConsumedSegments(hpMax, hpNext, step, segments);

						// 历史最大值：让"总次数"与"已消耗"都不因治疗/实例重建而回退
						string key = charName ?? "?";
						int prevMax;
						if (!_prodConsumedMax.TryGetValue(key, out prevMax))
						{
							prevMax = consumed;
						}
						else if (consumed > prevMax)
						{
							prevMax = consumed;
						}
						_prodConsumedMax[key] = prevMax;
						int total = segments;
						if (prevMax > total) { total = prevMax; }   // 防御：段数配置变小过
						int left = total - consumed;
						if (left < 0) { left = 0; }

						if (_izmProdReported.Add(key))
						{
							Info("IZM血量产出[" + key + "]：分段=" + segments
								+ " 每段血=" + step.ToString("0.##")
								+ " 满血=" + hpMax.ToString("0.##")
								+ " hpNext=" + hpNext.ToString("0.##")
								+ " → 已触发 " + consumed + " 次，显示剩余 " + left + " 次"
								+ "（治疗不影响：hpNext 单向递减）");
						}

						if (CatOn(6) && lines.Count < MaxTotalLines)
						{
							string prodLabel = "产出";
							try
							{
								string pt = (ReadMember(pcIzm, _fProdType, "produceType") as string) ?? "";
								if (pt.IndexOf("Brain", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									prodLabel = "脑光";
								}
								else if (pt.IndexOf("Coin", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									prodLabel = "金币";
								}
								else if (pt.IndexOf("Packet", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									prodLabel = "卡包";
								}
								else if (pt.Length > 0)
								{
									prodLabel = "阳光";
								}
							}
							catch { }
							Color c = (left > 0) ? ReadyColor : DisabledColor;
							AddLine(lines, prodLabel + " 剩 " + left + "/" + total + " 次", c);
						}
						}   // ← 结束 step/segments 防御性判断
					}
				}
			}
		}
		catch { }

		// ②.10b 「伪装」家族：**类自己内联的 hpNext**（v1.18.0，用户问"对伪装向日葵/伪装机枪射手是否有效"后补）
		//
		// ── 为什么必须单独一条（这是我第一版漏掉的）──────────────────────
		// 「伪装」系列走的**不是** `ProduceComponent`，而是每个类**自己**复制了一份同样的
		// 血量分段逻辑，字段直接挂在自己身上（都是 `public double hpNext / hpNextInterval`）：
		//
		//   TowerDefensePlantDisguiserGatling  (伪装机枪射手)：
		//       _Ready():        hpNextInterval = instance.hitpoints / 6.0;
		//                        hpNext = instance.hitpoints - hpNextInterval;
		//       BatchUpdate():   while (instance.hitpoints <= hpNext) { hpNext -= hpNextInterval; Fire(); }
		//       DestroySet():    while (hpNext >= 0.0) { hpNext -= hpNextInterval; num++; } Fire(num);
		//
		//   TowerDefensePlantDisguiserCherry   (伪装樱桃)   同款 → _explodeComponent.Explode()
		//   TowerDefensePlantDisguiserBlover   (伪装三叶草) 同款 → BlowMethod()
		//
		//   ⚠️ 它们的段数是**硬编码 6.0**（内联在 IL 里，读不到常量），
		//      与 `ProduceComponentDefinition.healthProductionSegments` 的默认值 6 相同。
		//      这里用 6 作为总次数；若哪天游戏改了那个 6.0，本行数字会偏大/偏小
		//      —— 已在 README 里标注这个前提。
		//
		//   ⇒ 通用识别规则：**角色实例上直接存在 `hpNext` + `hpNextInterval` 字段**
		//      （不是它某个组件上的）。这条规则自动覆盖整个伪装家族，
		//      以后游戏再加伪装植物也无需改本 Mod。
		//
		// ── 治疗会不会增加次数？同样**不会** ──────────────────────────────
		//   与 ProduceComponent 那条同源：`hpNext` 只在 `BatchUpdate` 里递减、
		//   只在 `_Ready()` 按满血重置；`Health()` 只改 hitpoints，碰不到它。
		try
		{
			float hpNext2 = 0f, step2 = 0f;
			bool hasInline = false;
			try
			{
				Type ct = character.GetType();
				FieldInfo fN = ct.GetField("hpNext",
					BindingFlags.Public | BindingFlags.Instance);
				FieldInfo fI = ct.GetField("hpNextInterval",
					BindingFlags.Public | BindingFlags.Instance);
				if (fN != null && fI != null)
				{
					object oN = fN.GetValue(character);
					object oI = fI.GetValue(character);
					if (oN != null && oI != null)
					{
						hpNext2 = ToFloat(oN);
						step2 = ToFloat(oI);
						hasInline = step2 > 0.0001f;
					}
				}
			}
			catch { }

			if (hasInline)
			{
				const int InlineSegments = 6;      // ← 与游戏内联的 `/ 6.0` 对应
				double hpMax2 = (double)step2 * InlineSegments;
				// ★ v1.19.2：同样要 −1（见 ConsumedSegments 注释）
				int consumed2 = ConsumedSegments(hpMax2, hpNext2, step2, InlineSegments);
				int left2 = InlineSegments - consumed2;
				if (left2 < 0) { left2 = 0; }

				// 按类名判定"产出型"还是"动作型"
				string tn = character.GetType().Name;
				bool isProducer = tn.IndexOf("DisguiserSunFlower", StringComparison.Ordinal) >= 0;
				string label2 = isProducer ? "脑光" : "次数";

				if (_izmProdReported.Add("inline:" + (charName ?? "?")))
				{
					Info("伪装内联血量产出[" + (charName ?? "?") + "] 类型=" + tn
						+ "：固化分段=" + InlineSegments
						+ " 每段血=" + step2.ToString("0.##")
						+ " hpNext=" + hpNext2.ToString("0.##")
						+ " → 已触发 " + consumed2 + " 次，剩余 " + left2 + " 次"
						+ (isProducer ? "（产出型）" : "（动作型：" + tn + "）"));
				}

				if (CatOn(6) && lines.Count < MaxTotalLines)
				{
					Color c2 = (left2 > 0) ? ReadyColor : DisabledColor;
					AddLine(lines, label2 + " 剩 " + left2 + "/" + InlineSegments + " 次", c2);
				}
			}
		}
		catch { }

		// ②.11 泡椒罐子（TowerDefensePlantJalaVase）—— 装填个数 + 下一发倒计时（v1.19.3）
		//
		// ── 机制（读源码，非推测）──────────────────────────────────────────
		// `Asset/Anime/Character/Plant/Star/JalaVase/Scene/TowerDefensePlantJalaVase.cs`：
		//     private const int MAX_JALA_COUNT = 4;
		//     public Array<TowerDefensePacketConfig> jalaList;   // 已装填的泡椒（≤4）
		//     public Array<double> timerList = {0,0,0,0};         // 每个泡椒各自的计时
		//     public double timeNeed = 50.0;                     // 到点即发射
		//     CanAddJala(): ... && jalaList.Count < 4            // 上限 = MAX_JALA_COUNT
		//     BatchUpdate(): foreach jala:
		//         if (timerList[i] < timeNeed) timerList[i] += delta;
		//         else { timerList[i] = 0; ExecuteJala(jalaList[i]); }   // ← 发射后清零重计
		// ⇒ **"装填次数" = `jalaList.Count`（0~4）**；每个泡椒装填后各自计时 `timeNeed` 秒发射一次。
		//
		// ── 为什么之前没显示 ──────────────────────────────────────────────
		//   本 Mod 原先只认**组件**（`cm.GetRuntime<T>()`）与少数几个角色类字段，
		//   而泡椒罐子的状态**全在角色类自己的 public 字段上**（没有对应组件），
		//   所以一条都没命中 ⇒ 什么都不显示（用户反馈"应该显示装填次数但没显示"）。
		//
		// ── 识别方式 ─────────────────────────────────────────────────────
		//   角色类型上**同时**存在 `jalaList` 与 `timeNeed` 字段 —— 足够独特，不会误伤别的植物。
		//   归类走「装填与核能」开关（CatOn(0)）：用户原话就是"装填次数"。
		//   上限读 `MAX_JALA_COUNT` 常量（`private const`，须用 `GetRawConstantValue()`，
		//   普通 `GetValue` 对 const 会抛 —— 本项目在"等级上限"那里踩过同样的坑）。
		try
		{
			Type jt = character.GetType();
			FieldInfo fJala = jt.GetField("jalaList",
				BindingFlags.Public | BindingFlags.Instance);
			FieldInfo fNeed = jt.GetField("timeNeed",
				BindingFlags.Public | BindingFlags.Instance);
			if (fJala != null && fNeed != null && lines.Count < MaxTotalLines)
			{
				int jn = 0;
				try
				{
					// ★ 必须用兼容 Array<T> 的读法：`jalaList` 是
					//   `Godot.Collections.Array<TowerDefensePacketConfig>`，
					//   而 Array<T> 与 Array **没有继承关系** ⇒ 原先写的
					//   `is Godot.Collections.Array` 恒 false ⇒ jn 永远为 0
					//   ⇒ 面板恒显示「装填 0/4」（用户反馈"不会正常计数"的根因）。
					jn = GodotArrayCount(fJala.GetValue(character));
				}
				catch { }
				int jmax = 4;
				try
				{
					FieldInfo fMax = jt.GetField("MAX_JALA_COUNT",
						BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
					if (fMax != null && fMax.GetRawConstantValue() is int mv && mv > 0)
					{
						jmax = mv;
					}
				}
				catch { }
				// 下一发倒计时 = min(timeNeed − timerList[i])，只统计"已装填"的那几个
				double need = 0.0;
				try
				{
					object o = fNeed.GetValue(character);
					if (o is double dd) { need = dd; }
					else if (o is float ff) { need = ff; }
				}
				catch { }
				double soonest = double.MaxValue;
				try
				{
					FieldInfo fT = jt.GetField("timerList",
						BindingFlags.Public | BindingFlags.Instance);
					if (fT != null)
					{
						// `timerList` 是 `Array<double>` —— 同样不能用非泛型 Array 通道，
						// 走与 TryReadFloatArray 同一套「泛型精确匹配」策略。
						System.Collections.Generic.List<double> tvals;
						if (TryReadDoubleArray(fT.GetValue(character), out tvals) && tvals != null)
						{
							int lim = (jn < tvals.Count) ? jn : tvals.Count;
							for (int i = 0; i < lim; i++)
							{
								double rem = need - tvals[i];
								if (rem < soonest) { soonest = rem; }
							}
						}
					}
				}
				catch { }

				if (_jalaReported.Add(charName ?? "?"))
				{
					Info("泡椒罐子[" + (charName ?? "?") + "]：装填=" + jn + "/" + jmax
						+ " timeNeed=" + need.ToString("0.##")
						+ " 下一发=" + ((soonest == double.MaxValue) ? "<无>" : soonest.ToString("0.###"))
						+ "s");
				}

				if (CatOn(0) && lines.Count < MaxTotalLines)
				{
					AddLine(lines, "装填 " + jn + "/" + jmax, (jn > 0) ? ReadyColor : DisabledColor);
				}
				if (jn > 0 && need > 0.0 && soonest != double.MaxValue
					&& CatOn(0) && lines.Count < MaxTotalLines)
				{
					double r = soonest;
					if (r < 0.0) { r = 0.0; }
					AddTimer(lines, "发射 " + r.ToString("0.0") + "s", BusyColor, need);
				}
			}
		}
		catch { }

		// ③ 土豆雷准备出土
		try
		{
			PotatoComponent potato = GetRuntimeSafe<PotatoComponent>(cm, PotatoInstanceId);
			if (potato != null && _fPotatoRun != null)
			{
				object run = _fPotatoRun.GetValue(potato);
				object rem = _fPotatoRemain != null ? _fPotatoRemain.GetValue(potato) : null;
				if (CatOn(7) && rem != null && lines.Count < MaxTotalLines)
				{
					double r = Convert.ToDouble(rem);
					bool running = (run is bool bb) && bb;
					if (running && r > 0)
					{
						AddTimer(lines, "准备 " + r.ToString("0.0") + "s", BusyColor, PotatoReadyTotal(potato));
					}
					else if (!running)
					{
						AddLine(lines, "准备 就绪", ReadyColor);
					}
				}
			}
			else if (potato == null && _potatoProbed.Add(charName ?? "?")
				&& ComponentListHasType(cm, "PotatoComponent"))
			{
				Info("土豆雷候选[" + (charName ?? "?") + "]：组件清单里有 PotatoComponent，"
					+ "但按 character.potato 取不到；该角色 InstanceId 注册表=" + InstanceIdKeysDump(cm));
			}
		}
		catch { }

		// ④ 篮球剩余投抛数——**仅 maxHitNum>0 的真"弹药"角色**：
		//   坚果系（Wallnut/Icenut 等 14 个）用 BowlingComponent 做"被击滚动"效果、
		//   没有 maxHitNum 配置（默认 0）——不筛会产生一排"剩余 0 发"噪音。
		try
		{
			BowlingComponent bowl = GetRuntimeSafe<BowlingComponent>(cm, BowlingInstanceId);
			if (CatOn(7) && bowl != null && lines.Count < MaxTotalLines)
			{
				// 0.35 兼容：hitNum/maxHitNum 仍是字段，ReadMember 同时支持属性回退
				object hit = ReadMember(bowl, _fBowlHit, "hitNum");
				object max = ReadMember(bowl, _fBowlMax, "maxHitNum");
				if (hit != null && max != null)
				{
					int maxLeft = Convert.ToInt32(max);
					if (maxLeft > 0)
					{
						int left = maxLeft - Convert.ToInt32(hit);
						AddLine(lines, "剩余 " + left + " 发", (left > 0) ? ReadyColor : DisabledColor);
					}
					else if (_bowlProbed.Add(charName ?? "?"))
					{
						Info("篮球[" + (charName ?? "?") + "]：maxHitNum=0（滚动型角色，按设计不显示）");
					}
				}
			}
			else if (bowl == null && _bowlProbed.Add(charName ?? "?")
				&& ComponentListHasType(cm, "BowlingComponent"))
			{
				Info("篮球候选[" + (charName ?? "?") + "]：组件清单里有 BowlingComponent，"
					+ "但按 character.bowling 取不到；该角色 InstanceId 注册表=" + InstanceIdKeysDump(cm));
			}
		}
		catch { }

		// ⑤ 投石车剩弹
		try
		{
			CatapultComponent cat = GetRuntimeSafe<CatapultComponent>(cm, CatapultInstanceId);
			if (CatOn(7) && cat != null && _fCatCur != null && _fCatMax != null && lines.Count < MaxTotalLines)
			{
				object cur = _fCatCur.GetValue(cat);
				object max = _fCatMax.GetValue(cat);
				if (cur != null && max != null)
				{
					int left = Convert.ToInt32(cur);
					int total = Convert.ToInt32(max);
					AddLine(lines, (total > 0) ? ("剩弹 " + left + "/" + total) : ("剩弹 " + left), (left > 0) ? ReadyColor : DisabledColor);
				}
			}
			else if (cat == null && _catProbed.Add(charName ?? "?")
				&& ComponentListHasType(cm, "CatapultComponent"))
			{
				Info("投石车候选[" + (charName ?? "?") + "]：组件清单里有 CatapultComponent，"
					+ "但按 character.catapult 取不到；该角色 InstanceId 注册表=" + InstanceIdKeysDump(cm));
			}
		}
		catch { }

		// ⑤.5 内卷投手（TowerDefensePlantCabbagepultInside）的**可累积弹数**
		//   —— 它不像加农炮/投石车那样有"弹药组件"，弹数是**角色类上的普通字段**，
		//      由「同种植物叠在一起」的 _Ready 逻辑互相 +1 累积，所以此前完全没显示。
		//
		//   ── 机制（解包源码 `Other/CabbagepultInside/Scene/TowerDefensePlantCabbagepultInside.cs`）──
		//     · `public int maxFireNum = 5;`        弹数上限（硬编码 5，不在 .tres 里）
		//     · `public int fireNum { get; set; }`  当前一次齐射的弹数（属性，初值 1）
		//     · `_Ready()` 里遍历 `GetNodesInGroup("PlantCabbagepultInside")`
		//       （组名 = `config.name`，见 TowerDefenseCharacter._Ready 的 `AddToGroup(config.name)`），
		//       给**场上每一株同种**都 `fireNum = Min(fireNum + 1, maxFireNum)`
		//       ⇒ 场上 N 株同种，每株都被 +N-1，即 **fireNum = min(N, 5)**。
		//       注意它是"每株各自持有"的值，不是共享池：种第 4 株时前三株也会再 +1。
		//     · 齐射时 `FireComponent.fireNumAtOnce = true`（定义文件实读），
		//       `FireConfiguredVolley()` 按 `Math.Max(1, fireNum)` 连发那么多个白菜；
		//       弹道高度 `catapultHeight + (i - (fireNum-1)/2) * 120`（PrepareVolleyProjectileData）。
		//   ── 显示口径 ──
		//     `弹数 N/M`（N=当前齐射发数，M=maxFireNum 上限，N 从 1 起）。
		//     颜色：N==M 用就绪绿（已满级），否则青蓝（还能继续叠）。
		//     归"战斗辅助"类 CatOn(7)（与咀嚼/消化/剩弹同一类）。
		try
		{
			FieldInfo fFireNumProp, fMaxFireNum;
			GetAccumFireFields(character.GetType(), out fFireNumProp, out fMaxFireNum);
			// ★★ 识别判据必须是**两个字段同时存在**：
			//   `_fireNum` 这个名字在游戏里有 **101 个植物类**都有（几乎每个射手/投手都有一份
			//   `[Export] fireNum` 属性镜像到 FireComponent.fireNum）—— 只认它会把所有射手的
			//   "齐射发数"都当成弹数显示出来（普通豌豆射手 `_fireNum = 2`，白白多一行）。
			//   而 **`maxFireNum` 全库只有 `TowerDefensePlantCabbagepultInside` 有**（mdprobe 实查）
			//   ⇒ 用"`_fireNum` + `maxFireNum` 成对出现"当身份判据，天然不误伤。
			if (fFireNumProp != null && fMaxFireNum != null)
			{
				int cur = ReadIntField(fFireNumProp, character, 1);
				int cap = ReadIntField(fMaxFireNum, character, 0);
				if (_accumFireReported.Add(charName ?? "?"))
				{
					Info("弹数[" + (charName ?? "?") + "]（角色级字段）：fireNum=" + cur
						+ " maxFireNum=" + cap);
				}
				if (CatOn(7) && cur > 0 && lines.Count < MaxTotalLines)
				{
					string txt = (cap > 0) ? ("弹数 " + cur + "/" + cap) : ("弹数 " + cur);
					AddLine(lines, txt, (cap > 0 && cur >= cap) ? ReadyColor : BusyColor);
				}
			}
		}
		catch { }

		// ⑥ 缠绕海草抓取数（TanglekelpComponent）——海草系 6 个（Tanglekelp/DoomTanglekelp/
		//   TanglekelpH/PlanternTanglekelp/InsaniKelp/僵尸 Snorkle）
		try
		{
			TanglekelpComponent tk = GetRuntimeSafe<TanglekelpComponent>(cm, TanglekelpInstanceId);
			if (EnableGrabLine && CatOn(7) && tk != null && _fTkCur != null && _fTkMax != null
				&& lines.Count < MaxTotalLines)
			{
				object tkCur = _fTkCur.GetValue(tk);
				object tkMax = _fTkMax.GetValue(tk);
				if (tkCur != null && tkMax != null)
				{
					int tkC = Convert.ToInt32(tkCur);
					int tkM = Convert.ToInt32(tkMax);
					if (_tkReported.Add(charName ?? "?"))
					{
						Info("抓取[" + (charName ?? "?") + "]：currentGrabNum=" + tkC
							+ " grabNum=" + tkM);
					}
					if (tkM > 0)
					{
						AddLine(lines, "抓取 " + tkC + "/" + tkM, (tkC < tkM) ? ReadyColor : DisabledColor);
					}
				}
			}
		}
		catch { }

		// ⑦ 墓碑破坏者吞噬墓碑（GravebusterComponent）
		//   配置 consumeDuration + 运行时 _consumeRunning/_consumeStartedAtMsec(ms)
		//   ⇒ 剩余 = consumeDuration − (now − startedAtMsec)/1000
		try
		{
			GravebusterComponent gb = GetRuntimeSafe<GravebusterComponent>(cm, GravebusterInstanceId);
			if (gb != null && _fGraveDur != null && _fGraveRun != null && _fGraveStart != null)
			{
				bool gbRun = (_fGraveRun.GetValue(gb) is bool gbB) && gbB;
				double dur = (_fGraveDur.GetValue(gb) != null)
					? Convert.ToDouble(_fGraveDur.GetValue(gb)) : 0.0;
				ulong started = (_fGraveStart.GetValue(gb) != null)
					? Convert.ToUInt64(_fGraveStart.GetValue(gb)) : 0UL;
				double remainG = 0.0;
				if (gbRun && dur > 0 && started > 0)
				{
					ulong nowMs = Godot.Time.GetTicksMsec();
					double elapsed = (nowMs >= started) ? (nowMs - started) / 1000.0 : 0.0;
					remainG = dur - elapsed;
					if (remainG < 0) { remainG = 0; }
				}
				if (gbRun && _gbReported.Add(charName ?? "?"))
				{
					Info("啃碑[" + (charName ?? "?") + "]：consumeDuration=" + dur.ToString("0.###")
						+ " → 剩余=" + remainG.ToString("0.###"));
				}
				if (CatOn(7) && gbRun && dur > 0 && remainG > 0 && remainG <= dur
					&& lines.Count < MaxTotalLines)
				{
					AddTimer(lines, "啃碑 " + remainG.ToString("0.0") + "s", BusyColor, dur);
				}
			}
		}
		catch { }

		// ⑩ 等级型植物（v1.17.0，用户需求）：**增压大喷菇（PlantStressShroom）** 与
		//   **豆荚壳（PlantPumpkinPea）** —— 这两只靠「叠种」升级，等级是它们最关键的数值，
		//   此前完全没显示（用户："cd显示mod不会正确显示增压大喷菇的等级，参考充能阳光显示等级"）。
		//
		//   机制（源码定案）：
		//     · `TowerDefensePlantStressShroom`（Chapter7）：`public int level = 1`、
		//       `private const int MaxLevel = 4`，`Cover()` 里
		//       `level = Mathf.Clamp(同种.level + 1, 1, 4)` → 每叠一株升一级；
		//       `SetAttackDamageForLevel`：伤害 = 20 + (lv-1)*20。
		//     · `TowerDefensePlantPumpkinPea`（Chapter7）：同样形态，`Clamp(… + 1, 1, 3)`，上限 3。
		//   显示口径（与"充能阳光菇/蓄能咖啡豆"的 `充能N` 对齐）：**`等级 N/M`**。
		//
		//   ⚠️ 识别判据：**必须带 `public void LevelSet(int)` 才算**——这是"叠种升级"型
		//      独有的公开接口；光看 `level` 字段会误伤 `TowerDefensePlantSunShroomCharge`
		//      （它也有 level，但那是"按时间充能"、已由 ②.10 分支接管并显示 `充能N`）。
		//      ⚠️ 与 ②.10 的先后顺序是**故意的**：充能类先接管，这里只兜住"剩下的"。
		bool levelHandled = false;
		try
		{
			FieldInfo fLv, fLvMax;
			GetLevelFields(character.GetType(), out fLv, out fLvMax);
			if (fLv != null)
			{
				// 排除充能类：它们由 ②.10 显示"充能N"，这里不重复。
				// 判据 = 有 `_chargeLevel`（蓄能咖啡豆）或 `_produceInterval`（充能阳光菇）。
				bool isChargeKind = (FindFieldAlong(character.GetType(), "_chargeLevel") != null)
					|| (FindFieldAlong(character.GetType(), "_produceInterval") != null);
				if (!isChargeKind)
				{
					int lv = ReadConstOrFieldInt(fLv, character, 0);
					int lvMax = ReadConstOrFieldInt(fLvMax, character, 0);
					levelHandled = true;
					if (_lvReported.Add(charName ?? "?"))
					{
						Info("等级[" + (charName ?? "?") + "]：类型=" + character.GetType().Name
							+ " level=" + lv + " MaxLevel=" + lvMax);
					}
					// 等级 1 = 刚种下、没有升级信息量 ⇒ 不占行（血条已经够挤）；
					// 升过级才显示，玩家一眼就知道"这株被叠过"。
					if (lv >= 2 && lines.Count < MaxTotalLines)
					{
						string lvTxt = (lvMax > 0)
							? ("等级 " + lv + "/" + lvMax)
							: ("等级 " + lv);
						AddLine(lines, lvTxt, ReadyColor);
					}
				}
			}
		}
		catch { }
		if (levelHandled)
		{
			return;
		}

		// ⑨ 速度倍率 + 攻速倍率（需求 5，归"等级与加速"类）：
		//   (a) 速度倍率：角色 buff 容器里的加速 buff（BuffCoffee / BuffMagicRootHaste 等）
		//       都带 `timeScaleValue : Double`（时间缩放 = 速度倍率）——取最大值。
		//   (b) 攻速倍率：AttackComponent 的 `attackIntervalBase / attackInterval`
		//       （间隔变小 = 攻速变快；杨桃系"经历火/冰后攻速提升"等效果最终都体现在这里）。
		//   显示：`加速 +N%` / `攻速 +N%`（就绪绿）。
		try
		{
			double spd = 1.0;
			double lastFireCur = 0.0;
			double lastFireBase = 0.0;
			int lastFireNum = 0;
			double lastTs = 1.0;
			var boostBuffs = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, object>>();
			// 诊断（v1.10.1）：倍率段执行探测——每角色一次，判定卡在哪一步
			try
			{
				if (_boostProbeReported.Add(charName ?? "?"))
				{
					FireComponent fcP = FindComponentOfType<FireComponent>(cm);
					AttackComponent acP = FindComponentOfType<AttackComponent>(cm);
					Info("倍率探测[" + (charName ?? "?") + "]：Fire=" + (fcP != null)
						+ " Attack=" + (acP != null)
						+ " fFireTimeScale=" + (_fFireTimeScale != null)
						+ " fAtkBase=" + (_fAtkIntervalBase != null)
						+ " buff容器=" + (character.buff != null));
				}
			}
			catch { }
			try
			{
				BuffComponent bc = character.buff;
				// 诊断（v1.10.7）：**首次"身上挂着 buff"时**列出 buff 键 —— 判断"到底有没有加成 buff"
				// （配合操作：点蓄能咖啡豆 / 等猫窝节奏触发后再看这条）
				try
				{
					if (bc != null && _fBuffDict != null)
					{
						System.Collections.IDictionary bd0
							= _fBuffDict.GetValue(bc) as System.Collections.IDictionary;
						if (bd0 != null && bd0.Count > 0 && _buffListReported.Add(charName ?? "?"))
						{
							var sb0 = new System.Text.StringBuilder();
							foreach (object k0 in bd0.Keys)
							{
								if (sb0.Length > 0) { sb0.Append(','); }
								sb0.Append(k0);
							}
							Info("buff列表[" + (charName ?? "?") + "]：" + sb0.ToString());
						}
					}
				}
				catch { }
				if (bc != null && _fBuffDict != null)
				{
					System.Collections.IDictionary bd
						= _fBuffDict.GetValue(bc) as System.Collections.IDictionary;
					if (bd != null)
					{
						// v1.10.9：收集"加成类" buff 的**键+配置对象**（配置对象里带数值，如
						// BuffTabooBean 的 _savedTimeScaleInit / time / currentTime）
						try
						{
							foreach (System.Collections.DictionaryEntry e8 in bd)
							{
								string ks8 = (e8.Key != null) ? e8.Key.ToString() : null;
								if (ks8 != null && IsBoostBuff(ks8) && boostBuffs.Count < 3)
								{
									boostBuffs.Add(new System.Collections.Generic.KeyValuePair<string, object>(
										ks8, e8.Value));
								}
							}
						}
						catch { }
						foreach (object bv in bd.Values)
						{
							if (bv == null)
							{
								continue;
							}
							FieldInfo fts = GetBuffTimeScaleField(bv.GetType());
							if (fts == null)
							{
								continue;
							}
							object tv = fts.GetValue(bv);
							if (tv != null)
							{
								double v = Convert.ToDouble(tv);
								if (System.Math.Abs(v - 1.0) > 0.0001)
								{
									spd = v;
								}
							}
						}
					}
				}
			}
			catch { }

			double atk = 1.0;
			try
			{
				AttackComponent ac2 = FindComponentOfType<AttackComponent>(cm);
				if (ac2 != null)
				{
					// 0.35 兼容：attackIntervalBase/attackInterval 目前仍是字段，用 ReadMember 双通道（字段+属性）读取
					object b0Obj = ReadMember(ac2, _fAtkIntervalBase, "attackIntervalBase");
					object c0Obj = ReadMember(ac2, _fAtkInterval, "attackInterval");
					double b0 = (b0Obj != null) ? Convert.ToDouble(b0Obj) : 0.0;
					double c0 = (c0Obj != null) ? Convert.ToDouble(c0Obj) : 0.0;
					if (b0 > 0 && c0 > 0)
					{
						atk = b0 / c0;
					}
				}
			}
			catch { }

			// (c) 发射型（FireComponent——绝大多数射手、杨桃系都用它，没有 AttackComponent）：
			//   `timeScale`（时间缩放，>1=加速）、`fireIntervalBase/fireInterval`（间隔变小=攻速快）、
			//   `fireNum/currentFireNum`（多发加成）。**杨桃"经历火/冰后攻速提升"的落点就在这里**。
			try
			{
				FireComponent fc = FindComponentOfType<FireComponent>(cm);
				if (fc != null)
				{
					// 0.35 兼容：FireComponent 的 timeScale/fireIntervalBase/fireInterval/fireNum/currentFireNum
					// 目前仍是字段；统一用 ReadMember（字段优先、属性回退）避免未来改属性时静默失效。
					object tsObj = ReadMember(fc, _fFireTimeScale, "timeScale");
					object b1Obj = ReadMember(fc, _fFireIntervalBase, "fireIntervalBase");
					object c1Obj = ReadMember(fc, _fFireInterval, "fireInterval");
					object fnObj = ReadMember(fc, _fFireNum, "fireNum");
					object fcnObj = ReadMember(fc, _fFireCurNum, "currentFireNum");
					double ts = (tsObj != null) ? Convert.ToDouble(tsObj) : 1.0;
					double b1 = (b1Obj != null) ? Convert.ToDouble(b1Obj) : 0.0;
					double c1 = (c1Obj != null) ? Convert.ToDouble(c1Obj) : 0.0;
					int fn = (fnObj != null) ? Convert.ToInt32(fnObj) : 0;
					int fcn = (fcnObj != null) ? Convert.ToInt32(fcnObj) : 0;
					if (System.Math.Abs(ts - 1.0) > 0.0001)
					{
						spd = ts;
					}
					lastFireCur = c1;
					lastFireBase = b1;
					lastFireNum = fn;
					lastTs = ts;
					if (b1 > 0 && c1 > 0)
					{
						atk = b1 / c1;
					}
					// 诊断一：**基线**——首次遇到该发射型角色就打一条（种下时的原始值）
					if (_fireReported.Add(charName ?? "?"))
					{
						Info("发射基线[" + (charName ?? "?") + "]：timeScale=" + ts.ToString("0.###")
							+ " 基础间隔=" + b1.ToString("0.###")
							+ " 当前间隔=" + c1.ToString("0.###")
							+ " 弹数=" + fcn + "/" + fn);
					}
					// 诊断二：**加成**——首次检测到加成时再打一条（与基线对比即知加成改了哪个字段）
					bool boosted = (ts > 1.0001) || (b1 > 0 && c1 > 0 && c1 < b1 - 0.0001)
						|| (fn > 0 && fcn > fn);
					// 变化诊断（v1.10.3）：记录每角色首次基线与当前值，偏离即打一条
					try
					{
						string bk = charName ?? "?";
						if (_fireBaseline.ContainsKey(bk))
						{
							double[] bv = _fireBaseline[bk];
							if ((System.Math.Abs(ts - bv[0]) > 0.001
								|| System.Math.Abs(b1 - bv[1]) > 0.001
								|| System.Math.Abs(c1 - bv[2]) > 0.001
								|| fn != (int)bv[3])
								&& _fireChangedReported.Add(bk))
							{
								Info("发射变化[" + bk + "]：基线(ts=" + bv[0].ToString("0.###")
									+ " base=" + bv[1].ToString("0.###")
									+ " cur=" + bv[2].ToString("0.###")
									+ " fn=" + (int)bv[3] + ") → 当前(ts=" + ts.ToString("0.###")
									+ " base=" + b1.ToString("0.###")
									+ " cur=" + c1.ToString("0.###")
									+ " fn=" + fn + ")");
							}
						}
						else
						{
							_fireBaseline[bk] = new double[] { ts, b1, c1, fn };
						}
					}
					catch { }
					if (boosted && _fireBoostedReported.Add(charName ?? "?"))
					{
						Info("发射加成[" + (charName ?? "?") + "]：timeScale=" + ts.ToString("0.###")
							+ " 基础间隔=" + b1.ToString("0.###")
							+ " 当前间隔=" + c1.ToString("0.###")
							+ " 弹数=" + fcn + "/" + fn);
					}
				}
			}
			catch { }

			if ((System.Math.Abs(spd - 1.0) > 0.001 || System.Math.Abs(atk - 1.0) > 0.001) && _buffReported.Add(charName ?? "?"))
			{
				Info("倍率[" + (charName ?? "?") + "]：速度倍率=" + spd.ToString("0.###")
					+ " 攻速倍率=" + atk.ToString("0.###"));
			}
			// (d) 角色级**伤害缩放**（如狂热星 FeverStar 的 `damageScale`）——基线对比 → `伤害 ±N%`。
			//   v1.10.5：用户的"狂热星也有类似提升"实为伤害加成（该类带 damageScale/projectileScale）。
			try
			{
				FieldInfo fDmg = GetDmgField(character.GetType());
				if (fDmg != null && fDmg.GetValue(character) != null)
				{
					double dm = Convert.ToDouble(fDmg.GetValue(character));
					string bk3 = charName ?? "?";
					double dmBase;
					if (_dmgBaseline.TryGetValue(bk3, out dmBase))
					{
						if (System.Math.Abs(dm - dmBase) > 0.001)
						{
							if (_dmgChangedReported.Add(bk3))
							{
								Info("伤害变化[" + bk3 + "]：基线=" + dmBase.ToString("0.###")
									+ " → 当前=" + dm.ToString("0.###"));
							}
							if ((!isZombieBoost || _showZombieBoost) && CatOn(8) && lines.Count < MaxTotalLines)
							{
								double rr = (dmBase > 0.0001) ? (dm / dmBase) : 1.0;
								if (rr > 1.0001)
								{
									AddLine(lines, "伤害 +" + ((rr - 1.0) * 100.0).ToString("0") + "%", ReadyColor);
								}
								else if (rr < 0.9999)
								{
									AddLine(lines, "伤害 -" + ((1.0 - rr) * 100.0).ToString("0") + "%", DisabledColor);
								}
							}
						}
					}
					else
					{
						_dmgBaseline[bk3] = dm;
					}
				}
			}
			catch { }

			if ((!isZombieBoost || _showZombieBoost) && CatOn(8) && lines.Count < MaxTotalLines)
			{
				// ★ v1.10.4：以"种下时的实测值"为基线，只显示**真实变化**——
				//   游戏里不少植物天生 base≠cur（如间隔 1.5 vs 3），拿标称值当基准会产生
				//   常驻噪音（"攻速 -50%"）却漏掉真实变化（寒冰杨桃的"弹数 +1"）。
				// (1) 速度倍率：**绝对倍率**（来自加速 buff 的 timeScaleValue）——不依赖基线，
				//     这样"非发射型但有加速 buff 的角色"也能显示（v1.10.6）。buff 在=加成中。
				// ★ v1.15.2 **回退**：`character.timeScale` **不能用作"植物加速倍率"**——
				//   实测它含**游戏全局快进倍率**（日志：所有植物恒为 3），与 buff 倍率相乘后
				//   产生离谱值（用户报"毁灭咖啡豆+咖啡三叶草 → +1400%"）。
				//   恢复：`spd` 只来自 buff 的 timeScaleValue / FireComponent.timeScale。
				if (spd > 1.0001)
				{
					AddLine(lines, "加速 +" + ((spd - 1.0) * 100.0).ToString("0") + "%", ReadyColor);
				}
				else if (spd < 0.9999)
				{
					// ★ v1.27.0（zombie-dev-a 2026-11-08 指出的"植物侧反向显示风险"）：
					//   `timeScaleValue` 同时被**减速**语义的 buff 使用
					//   （如 `TowerDefenseCharacterBuffAttackSpeedDown.timeScaleValue = 0.5`、
					//   `BuffComponent.cs:69` 的 `RuneStormSlow` 同族）⇒ spd < 1 是**减速**，
					//   以前写成「加速 -50%」语义是反的（玩家会以为"反向加速"）。
					//   现改为「减速 50%」，方向与颜色（灰=负面）都对得上。
					AddLine(lines, "减速 " + ((1.0 - spd) * 100.0).ToString("0") + "%", DisabledColor);
				}
				// (1.2) 攻速：**标称间隔 / 当前间隔**（>1 = 比标称更快，即被加成）——
				//   猫窝"使种在猫窝内的猫尾草类植物攻速翻倍"的落点就在这里
				//   （标称 1.5 → 实际 0.75 = 攻速 +100%）。只显示"变快"（变慢属天生差异，避免噪音）。
				if (lastFireBase > 0.0001 && lastFireCur > 0.0001 && lines.Count < MaxTotalLines)
				{
					double ratioF = lastFireBase / lastFireCur;
					if (ratioF > 1.0001)
					{
						AddLine(lines, "攻速 +" + ((ratioF - 1.0) * 100.0).ToString("0") + "%", ReadyColor);
					}
				}
				// (1.4) ★ **猫窝加速**（v1.15.0 由新解包源码**定案**）——
				//   `FireComponent.cs`：`public bool hasCatPumpkin;`（每 30 物理帧检测：
				//   `physiqueTypeFlags & 0x100` 的猫尾草类且 `parent.cell.HasCharacter("PlantCatPumpkin")`）；
				//   倍率来自 `GetCatPumpkinFireRateScale()` —— **`return 2f`（×2）**，
				//   且同时作用于发射计时器（`timerRunScale *= ...`）与动画
				//   （`sprite.timeScale = ... * GetCatPumpkinFireRateScale()`）。
				//   ⇒ 直接读 hasCatPumpkin 显示"猫窝加速 ×2"（比此前"动画×6"的间接观测准确）。
				try
				{
					ComponentManager cm15 = character.componentManager;
					if (cm15 != null)
					{
						FireComponent fc15 = FindComponentOfType<FireComponent>(cm15);
						bool hp15 = false;
						try { hp15 = (fc15 != null) && fc15.hasCatPumpkin; } catch { }
						if (hp15 && lines.Count < MaxTotalLines)
						{
							AddLine(lines, "猫窝加速 ×2", ReadyColor);
						}
						if (_obstacleHpReported.Add("CAT|" + (charName ?? "?")))
						{
							Info("猫窝加速判定[" + (charName ?? "?") + "]：Fire=" + (fc15 != null)
								+ " hasCatPumpkin=" + hp15);
						}
					}
				}
				catch { }
				// (1.5) 加成 buff 名 + **数值**（v1.10.9，如"毁灭加成 +200%"或"毁灭加成 12.3s"）——
				//       倍率优先（_savedTimeScaleInit 与当前 timeScale 之比），算不出则显示剩余时长。
				for (int bi = 0; bi < boostBuffs.Count && lines.Count < MaxTotalLines; bi++)
				{
					string bkey = boostBuffs[bi].Key;
					object bcfg = boostBuffs[bi].Value;
					string valStr = "";
					double savedTs = 0.0;
					bool hasSaved = false;
					try
					{
						if (bcfg != null)
						{
							FieldInfo fSaved = FindFieldAlong(bcfg.GetType(), "_savedTimeScaleInit");
							FieldInfo fHas = FindFieldAlong(bcfg.GetType(), "_hasSavedTimeScaleInit");
							if (fSaved != null && fSaved.GetValue(bcfg) != null)
							{
								savedTs = Convert.ToDouble(fSaved.GetValue(bcfg));
							}
							if (fHas != null && (fHas.GetValue(bcfg) is bool hb8))
							{
								hasSaved = hb8;
							}
							// 倍率：当前 timeScale / 保存值
							if (hasSaved && savedTs > 0.0001 && lastTs > 0.0001
								&& System.Math.Abs(lastTs - savedTs) > 0.0001)
							{
								double rr8 = lastTs / savedTs;
								valStr = " +" + ((rr8 - 1.0) * 100.0).ToString("0") + "%";
							}
							else
							{
								// 退化：显示剩余时长
								FieldInfo fT8 = FindFieldAlong(bcfg.GetType(), "time");
								FieldInfo fC8 = FindFieldAlong(bcfg.GetType(), "currentTime");
								double bt8 = (fT8 != null && fT8.GetValue(bcfg) != null)
									? Convert.ToDouble(fT8.GetValue(bcfg)) : 0.0;
								double bc8 = (fC8 != null && fC8.GetValue(bcfg) != null)
									? Convert.ToDouble(fC8.GetValue(bcfg)) : 0.0;
								if (bt8 > bc8)
								{
									valStr = " " + (bt8 - bc8).ToString("0.0") + "s";
								}
							}
						}
					}
					catch { }
					if (_buffValReported.Add((charName ?? "?") + "|" + bkey))
					{
						Info("加成值[" + (charName ?? "?") + "/" + bkey + "]：savedTs="
							+ savedTs.ToString("0.###") + " hasSaved=" + hasSaved
							+ " 当前timeScale=" + lastTs.ToString("0.###")
							+ " → 显示\"" + valStr + "\"");
					}
					AddLine(lines, BoostBuffName(bkey) + "加成" + valStr, ReadyColor);
				}
				// (2) 弹数/攻速：以种下基线对比（天生差异不算）
				double[] bv2;
				if (_fireBaseline.TryGetValue(charName ?? "?", out bv2))
				{
					// 弹数变化（多发加成）——寒冰杨桃实测 1→2
					// ★ v1.25.0：**可累积弹数型角色（内卷投手）跳过这条增量行** ——
					//   它的 FireComponent.fireNum 是角色字段 `fireNum` 的镜像，叠种后同样会 +1，
					//   若不跳过就会与 ⑤.5 的绝对值行（`弹数 3/5`）同时出现，一株植物两行弹数。
					//   判据与 ⑤.5 一致：`_fireNum` + `maxFireNum` 成对存在。
					bool accumFireRole = false;
					try
					{
						accumFireRole = (FindFieldAlong(character.GetType(), "_fireNum") != null)
							&& (FindFieldAlong(character.GetType(), "maxFireNum") != null);
					}
					catch { }
					int fnDelta = lastFireNum - (int)bv2[3];
					if (fnDelta > 0 && !accumFireRole)
					{
						AddLine(lines, "弹数 +" + fnDelta, ReadyColor);
					}
					// （攻速已由 (1.2) 的"标称 vs 当前"通道处理——它才是猫窝类加成的落点）
				}
			}
		}
		catch (Exception exBoost)
		{
			if (_boostProbeReported.Add("EX|" + (charName ?? "?")))
			{
				Warn("倍率段异常[" + (charName ?? "?") + "]：" + exBoost.Message);
			}
		}

		// ⑧ 疯狂海草（InsaniKelp）：**点击生成僵尸**，点击冷却 = 它计时器里的 "Open" 键
		//   （定义实读 timerDictionary = { "Open": 2.0 } ——"至少两秒才能成功点击"即此冷却）。
		//   冷却中 → `点击 X.Xs`（青蓝）；就绪 → `可点击`（绿）。
		//   （它的 "Open" 键在 ② 计时器分支被跳过，由本段专门接管，避免"张开"文案重复。）
		try
		{
			if (character.GetType().Name.Contains("InsaniKelp"))
			{
				CharacterTimerComponent tc2
					= GetRuntimeSafe<CharacterTimerComponent>(cm, TimerInstanceId);
				if (tc2 != null && _fTimerRun != null && _fTimerWait != null)
				{
					System.Collections.IDictionary runDic2
						= _fTimerRun.GetValue(tc2) as System.Collections.IDictionary;
					System.Collections.IDictionary waitDic2
						= _fTimerWait.GetValue(tc2) as System.Collections.IDictionary;
					System.Collections.IDictionary curDic2 = (_fTimerCur != null)
						? _fTimerCur.GetValue(tc2) as System.Collections.IDictionary : null;
					if (runDic2 != null && runDic2.Contains("Open"))
					{
						bool on2 = (runDic2["Open"] is bool b2) && b2;
						double w2 = (waitDic2 != null && waitDic2.Contains("Open"))
							? Convert.ToDouble(waitDic2["Open"]) : 0.0;
						double c2 = (curDic2 != null && curDic2.Contains("Open"))
							? Convert.ToDouble(curDic2["Open"]) : 0.0;
						double rem2 = w2 - c2;
						if (rem2 < 0) { rem2 = 0; }
						if (_spawnReported.Add(charName ?? "?"))
						{
							Info("点击[" + (charName ?? "?") + "]：Open运行中=" + on2
								+ " 冷却时长=" + w2.ToString("0.###")
								+ " 当前值=" + c2.ToString("0.###")
								+ " → 剩余=" + rem2.ToString("0.###"));
						}
						if (EnableKelpClick && lines.Count < MaxTotalLines)
						{
							if (on2 && rem2 > 0)
							{
								AddTimer(lines, "点击 " + rem2.ToString("0.0") + "s", BusyColor, w2);
							}
							else if (!on2)
							{
								AddLine(lines, "可点击", ReadyColor);
							}
						}
					}
				}
			}
		}
		catch { }

		// ★★ v1.26.0：**僵尸专属附加行** —— 全文件唯一调用点。
		//   31 个僵尸的分支分别写在 ZombieCdA.cs（A 批）/ ZombieCdB.cs（B 批），
		//   这里是它们进入显示管线的唯一入口（受「显示僵尸冷却」开关门控，
		//   非僵尸角色 / 开关关闭 / 行数已满 时直接返回，零开销）。
		TryCollectZombieCdLines(cm, character, charName, lines);

		// ★★ v1.27.0：**植物侧附加行**（PlantCdExtra.cs / shovel）—— 全文件唯一调用点。
		//   外层只判总开关；分类开关由实现方自己判（见契约 v1.2 §11）。
		try
		{
			if (_enabled && !IsZombieCdHost(character, charName) && lines.Count < MaxTotalLines)
			{
				CollectPlantExtraLines(cm, character, charName, lines);
			}
		}
		catch (Exception ex) { WarnOnceZombie(ref _plantExtraFaultReported, "植物附加", ex); }
	}

	private bool _plantExtraFaultReported;


	// ================================================================ v1.26.0 僵尸专属附加行扩展点
	//
	// ── 设计（为什么用 partial 方法而不是虚函数/委托）────────────────────────
	//   · 本类是 sealed 的运行时入口，玩家侧不能派生，虚函数没有落点；
	//   · 委托/事件需要注册时机与空判，且会引入额外的静态状态与生命周期问题；
	//   · **partial 方法**是零成本抽象：有实现就内联调用，没实现（例如某人还没动工）
	//     编译器直接把调用点删掉 ⇒ **a/b 任一方没写完都不会导致编译失败**，也不会互相阻塞。
	//   · 两个实现点**按文件分开**（A / B 各一个），避免两个人抢同一个方法导致重复定义。
	//
	/// <summary>
	/// 僵尸附加行的 **A 批实现点**（ZombieCdA.cs，zombie-dev-a 维护：16 个僵尸）。
	/// 只在 `character` 是**僵尸类或骨堆类**、且「显示僵尸冷却」开关打开、且行数未满时被调用。
	/// **实现规则见 `研究-僵尸CD\00-框架与契约.md`**。
	/// </summary>
	partial void CollectZombieCdLinesA(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>
	/// 僵尸附加行的 **B 批实现点**（ZombieCdB.cs，zombie-dev-b 维护：15 个僵尸）。
	/// 语义与 A 完全相同，只是拆文件避免冲突。
	/// </summary>
	partial void CollectZombieCdLinesB(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>
	///僵尸附加行的 **C批实现点**（ZombieCdC.cs，0.33.0新增7只僵尸）。
	///语义与 A/B完全相同：门控（僵尸类型 / 「显示僵尸冷却」开关 /总开关 /行数）已在外层做过。
	/// </summary>
	partial void CollectZombieCdLinesC(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>
	///僵尸附加行的 **D批实现点**（ZombieCdD.cs，0.34.0新增6只僵尸）。
	///语义与 A/B/C 相同：门控已在外层做过。
	/// </summary>
	partial void CollectZombieCdLinesD(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	// ================================================================ v1.27.0 图鉴静态 CD 扩展点
	//
	// ── 为什么另开一对 partial（而不是复用上面两个）────────────────────────
	//   图鉴（格子/详情面板预览）里**没有可用的运行时状态**：详情面板虽然会实例化真角色，
	//   但 `inGame=false` + 状态机 dispatch 关闭 ⇒ 计时器永不推进，读"剩余"只会得到 0/初始值。
	//   ⇒ 图鉴只能显示**配置里的"满 CD 总时长"**，数据源是各僵尸类的常量/`[Export]` 默认值/
	//     `*TimerComponentDefinition.tres` 的 `timerDictionary`，与运行时实例无关。
	//   ⇒ 入参只有身份字符串（`charName` = `characterConfig.name`，`saveKey` = packet 键），
	//     没有 `ComponentManager`、没有 `TowerDefenseCharacter`。
	//
	/// <summary>
	/// 图鉴静态 CD 的 **A 批实现点**（ZombieCdA.cs）。只能拿到身份字符串，写 `AddLine` 即可
	/// （`Total=0` ⇒ 不参与「只显示 ≥5 秒」）。**不要判开关**（外层已判）。最多 3 行。
	/// </summary>
	partial void CollectAlmanacStaticCdA(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>图鉴静态 CD 的 **B 批实现点**（ZombieCdB.cs），语义同 A。</summary>
	partial void CollectAlmanacStaticCdB(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);


	/// <summary>图鉴静态 CD的 **C批实现点**（ZombieCdC.cs，0.33.0新增僵尸），语义同 A/B。</summary>
	partial void CollectAlmanacStaticCdC(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>图鉴静态 CD 的 **D批实现点**（ZombieCdD.cs，0.34.0新增僵尸），语义同 A/B/C。</summary>
	partial void CollectAlmanacStaticCdD(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>
	/// 图鉴静态 CD 的 **植物侧实现点**（PlantCdExtra.cs，shovel 维护）。
	/// `charName` = `characterConfig.name`（如 `PlantDoomSunFlower`）。
	/// </summary>
	partial void CollectAlmanacStaticCdPlant(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	// ================================================================ v1.27.0 植物侧扩展点
	//
	/// <summary>
	/// **战斗内**植物附加行实现点（PlantCdExtra.cs，shovel 维护）。
	/// 与僵尸通道并列，在 `TryCollectInfo` 末尾被调用一次；外层只判总开关，
	/// **分类开关由实现方自己判**（不同植物归不同类，见 00-框架与契约.md v1.2 §11）。
	/// </summary>
	partial void CollectPlantExtraLines(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines);

	/// <summary>
	/// 「僵尸附加行」总闸门：类型判定 + 开关门控 + 行数上限，然后分别调用 A / B 两个实现点。
	///
	/// **不变量**（给 a/b 的保证）：
	///   1. 进到这里时 `character` 是**「僵尸类」或「骨堆类」**——
	///      最常见是 `TowerDefenseZombie` 及其子类（可以直接强转）；
	///      ★ v1.26.1 例外：`TowerDefenseSkeleton`（骷髅伽刚特尔的骨堆，30 秒复活计时）
	///      继承链是 `TowerDefenseSkeleton : TowerDefenseGravestone : TowerDefenseCharacter`，
	///      **不是**僵尸 ⇒ **不要**无条件 `(TowerDefenseZombie)character` 强转，
	///      判断身份请用 `charName` / `character.GetType().Name`（这也是 a/b 现在的写法）。
	///   2. 进到这里时 `_showZombieCd == true`，且总开关 `_enabled == true`（外层已判）；
	///   3. `lines` 非 null 且 `lines.Count < MaxTotalLines`，但**你们自己追加后要自己判**
	///      `lines.Count < MaxTotalLines`，否则会超出 6 行 Label 的容量（多出的行不显示）；
	///   4. 异常已被吞：你们的实现里**也请**整体 try/catch，别让一个僵尸把整条管线带崩。
	/// </summary>
	private void TryCollectZombieCdLines(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		try
		{
			if (lines == null || lines.Count >= MaxTotalLines) { return; }
			if (!_showZombieCd || !_enabled) { return; }
			if (!IsZombieCdHost(character, charName)) { return; }
			if (cm == null) { return; }

			try { CollectZombieCdLinesA(cm, character, charName, lines); }
			catch (Exception ex) { WarnOnceZombie(ref _zbAFaultReported, "A", ex); }

			try { CollectZombieCdLinesB(cm, character, charName, lines); }
			catch (Exception ex) { WarnOnceZombie(ref _zbBFaultReported, "B", ex); }
			try { CollectZombieCdLinesC(cm, character, charName, lines); }
			catch (Exception ex) { WarnOnceZombie(ref _zbCFaultReported, "C", ex); }
			try { CollectZombieCdLinesD(cm, character, charName, lines); }
			catch (Exception ex) { WarnOnceZombie(ref _zbDFaultReported, "D", ex); }
		}
		catch { }
	}

	/// <summary>
	/// 本通道放行的**宿主类型**（v1.26.1 起不只是僵尸）：
	///   ① `TowerDefenseZombie` 及其子类 —— 31 个僵尸里的绝大多数；
	///   ② **骨堆 `TowerDefenseSkeleton`**（骷髅伽刚特尔死亡动画播完后留下的 30 秒复活计时实体）。
	///      它的继承链是 `TowerDefenseSkeleton : TowerDefenseGravestone : TowerDefenseCharacter`，
	///      **不是僵尸**，但数据齐全可显示：`TowerDefenseSkeleton.cs:12/:14`
	///      `public double timer; public double time = 30.0;`，`:34-38` 累加、`:49-56` 满 30 秒生成
	///      `ZombieSkeletuar` 并 `over = true`；配置 `GraveStone\Skeleton\Config\TowerDefenseSkeleton.tres`
	///      `hitpoints=3000 / packetCooldown=30`。
	///
	/// ⚠️ **普通墓碑不放行**：`TowerDefenseGravestone` 是所有墓碑的共同基类，若按基类放行，
	///   普通墓碑（GraveStoneTarget 等）也会进来。这里只认**类名/配置名里明确带 Skeleton 的**，
	///   即 `charName == "Skeleton"` 或类名 `TowerDefenseSkeleton`（含其未来子类名带 Skeleton 的）。
	/// </summary>
	private static bool IsZombieCdHost(TowerDefenseCharacter character, string charName)
	{
		if (IsZombieChar(character)) { return true; }
		try
		{
			if (character == null) { return false; }
			string tn = character.GetType().Name;
			if (tn == "TowerDefenseSkeleton") { return true; }
			if (string.Equals(charName, "Skeleton", StringComparison.Ordinal)) { return true; }
			// 兜底：骨堆的盔甲/变体若派生新类，类名里一定带 Skeleton；
			// 同时**必须**确属墓碑体系，避免其它同名巧合类型被误放行。
			if (!string.IsNullOrEmpty(tn) && tn.IndexOf("Skeleton", StringComparison.Ordinal) >= 0
				&& (character is TowerDefenseGravestone))
			{
				return true;
			}
		}
		catch { }
		return false;
	}

	private bool _zbAFaultReported;
	private bool _zbBFaultReported;

	/// <summary>僵尸分支异常只报一次（每个批次一个标志），不刷屏。</summary>
	private void WarnOnceZombie(ref bool flag, string batch, Exception ex)
	{
		if (flag) { return; }
		flag = true;
		Warn("僵尸CD[" + batch + "批] 读取异常（本条只报一次）：" + ex.Message);
	}

	// ---------------------------------------------------------------- 给 a/b 的公共助手
	//
	// ★ 这三个文件是**同一个类** ⇒ 本文件里的 private 成员在 ZombieCdA/B.cs 里**直接用**：
	//     AddLine(lines, 文本, 颜色)                    非计时行（Total=0，不参与「只显示≥5秒」过滤）
	//     AddTimer(lines, 文本, 颜色, 总时长)            计时行（总时长 < 4.9 秒会被过滤）
	//     BusyColor / ReadyColor / DisabledColor         青蓝(进行中) / 绿(就绪) / 灰(失效)
	//     CatOn(9)                                       「显示僵尸冷却」开关（外层已判，防御性用）
	//     MaxTotalLines(=6) / MaxTimerLines(=3)          行数上限
	//     charName                                       该僵尸 config.name（如 "ZombieNormalDoomShroom"）
	//     character / cm                                角色实例与组件管理器
	//   ⚠️ **不要**在 ZombieCdA/B.cs 里重新定义 AddLine / AddTimer / FindFieldAlong 等同名成员，
	//      否则就是 CS0111 重复定义、整包编译失败。

	/// <summary>
	/// 僵尸字段的**沿类型链查找 + 缓存**（`TowerDefenseZombie` → `TowerDefenseCharacter` → … 都会找）。
	/// 键 = 类型全名 + "|" + 字段名 ⇒ 同一僵尸类型的反射只做一次，扫全树也不怕。
	/// 找不到返回 null（调用方判空即可，绝不抛）。
	/// </summary>
	private static FieldInfo ZombieField(Type t, string name)
	{
		if (t == null || string.IsNullOrEmpty(name)) { return null; }
		string key = t.FullName + "|" + name;
		FieldInfo hit;
		if (_zbFieldCache.TryGetValue(key, out hit)) { return hit; }
		hit = FindFieldAlong(t, name);
		_zbFieldCache[key] = hit;
		return hit;
	}

	private static readonly System.Collections.Generic.Dictionary<string, FieldInfo> _zbFieldCache =
		new System.Collections.Generic.Dictionary<string, FieldInfo>();

	/// <summary>读字段为 double（取不到 / 类型不符 ⇒ 返回 fallback，绝不抛）。</summary>
	private static double ZombieNum(object obj, FieldInfo f, double fallback)
	{
		try
		{
			if (obj != null && f != null)
			{
				object v = f.GetValue(obj);
				if (v != null) { return Convert.ToDouble(v); }
			}
		}
		catch { }
		return fallback;
	}

	/// <summary>读字段为 bool（取不到 / 类型不符 ⇒ false，绝不抛）。</summary>
	private static bool ZombieFlag(object obj, FieldInfo f)
	{
		try
		{
			if (obj != null && f != null)
			{
				object v = f.GetValue(obj);
				if (v is bool b) { return b; }
			}
		}
		catch { }
		return false;
	}

	/// <summary>
	/// 该角色是不是**僵尸**（`TowerDefenseZombie` 及其子类）。
	/// 用强类型判定而不是类名/名单 —— 31 个僵尸只是"要显示的清单"，不是"全部僵尸"；
	/// 将来新增僵尸只要类继承链正确，框架自动放行（只不过没人写分支就不显示）。
	/// </summary>
	private static bool IsZombieChar(TowerDefenseCharacter character)
	{
		try
		{
			return character != null && (character is TowerDefenseZombie);
		}
		catch { return false; }
	}

	/// <summary>
	/// `charName` 是否命中给定的一组角色名（`config.name`，如 "ZombieNormalDoomShroom"）。
	/// 用于"同一个类被多个僵尸复用"或需要兼容旧 key 的场合；精确匹配、区分大小写。
	/// </summary>
	private static bool ZombieNameIs(string charName, params string[] names)
	{
		if (string.IsNullOrEmpty(charName) || names == null) { return false; }
		for (int i = 0; i < names.Length; i++)
		{
			if (string.Equals(charName, names[i], StringComparison.Ordinal)) { return true; }
		}
		return false;
	}

	/// <summary>
	/// 可显示性的**统一判据**（写进契约文档，a/b 照此结论写"不可显示"的理由）：
	///   能同时读到「剩余时间」和「总时长」⇒ 可显示；否则只能显示状态文字或判为不可显示。
	/// 这里给个现成的：`remaining &gt; 0 且 total &gt; 0`。
	/// </summary>
	private static bool ZombieCdDisplayable(double remaining, double total)
	{
		return remaining > 0.0 && total > 0.0;
	}

	// ================================================================ v1.27.0 图鉴静态 CD 通道
	//
	// 设计要点（证据见 报告-图鉴CD.md）：
	//   · 图鉴**格子**（`AlmanacZombieWidow`）根本没有实体 ⇒ 只能静态值；
	//   · 图鉴**详情面板**（`InformationPanel`）会实例化真角色，但 `inGame=false` +
	//     状态机 dispatch 关闭 ⇒ 计时器永不推进 ⇒ 运行时"剩余"没有意义；
	//   · ⇒ 图鉴一律走**静态通道**：`currentPacketConfig` → `characterConfig.name` → 静态表，
	//     文案前缀「满CD：」明确区分"满 CD 总时长"与战斗内"剩余"；
	//   · 战斗内运行时通道完全不受影响（两条通道开关也相互独立）。

	private bool _almanacFaultReported;
	private ulong _almanacEnsureFrame;

	/// <summary>
	/// 扫描整棵树里的 `InformationPanel`（图鉴的 `%ZombieInformationPanel` / `%PlantInformationPanel`
	/// 都是它），把静态 CD 叠加行安排上。没有面板时什么都不做。
	/// </summary>
	private void TickAlmanacCd()
	{
		try
		{
			if (_tree == null || !GodotObject.IsInstanceValid(_tree)) { return; }
			Node root = _tree.Root;
			if (root == null || !GodotObject.IsInstanceValid(root)) { return; }
			int panels = 0;
			WalkAlmanacPanels(root, ref panels);
		}
		catch (Exception ex)
		{
			if (!_almanacFaultReported)
			{
				_almanacFaultReported = true;
				Warn("图鉴静态CD异常（本条只报一次）：" + ex.Message);
			}
		}
	}

	private void WalkAlmanacPanels(Node node, ref int panels)
	{
		if (node == null || !GodotObject.IsInstanceValid(node)) { return; }
		try
		{
			if (node is InformationPanel panel)
			{
				panels++;
				RefreshAlmanacPanelLabel(panel);
			}
		}
		catch { }
		Godot.Collections.Array<Node> kids = node.GetChildren();
		for (int i = 0; i < kids.Count; i++)
		{
			WalkAlmanacPanels(kids[i], ref panels);
		}
	}

	/// <summary>把一个 `InformationPanel` 上的静态 CD 叠加行刷新（无内容则隐藏）。</summary>
	private void RefreshAlmanacPanelLabel(InformationPanel panel)
	{
		try
		{
			if (panel == null || !GodotObject.IsInstanceValid(panel)) { return; }
			// ★ v1.30.1：先找**直接子节点**（首次/关闭后），再递归找（v1.30.1 起标签会被放进
			//   正文 VBox，`GetNodeOrNull` 只查直接子节点 ⇒ 之前每 30 帧新建一个，导致图鉴里
			//   出现多条重复的「满CD」行）。
			Label lbl = panel.GetNodeOrNull<Label>(AlmanacCdLabelName);
			if (lbl == null || !GodotObject.IsInstanceValid(lbl))
			{
				lbl = panel.FindChild(AlmanacCdLabelName, true, false) as Label;
			}

			if (!_enabled || !_showAlmanacCd)
			{
				if (lbl != null && GodotObject.IsInstanceValid(lbl)) { lbl.Visible = false; }
				return;
			}

			string text = BuildAlmanacCdText(panel);
			if (string.IsNullOrEmpty(text))
			{
				if (lbl != null && GodotObject.IsInstanceValid(lbl)) { lbl.Visible = false; }
				return;
			}

			if (lbl == null || !GodotObject.IsInstanceValid(lbl))
			{
				lbl = new Label();
				lbl.Name = AlmanacCdLabelName;
				lbl.ZIndex = 300;
				lbl.MouseFilter = Control.MouseFilterEnum.Ignore;
				lbl.HorizontalAlignment = HorizontalAlignment.Center;
				lbl.VerticalAlignment = VerticalAlignment.Center;
				// ★ v1.30.1：**禁止自动换行**。此前用 WordSmart + 锚点 BottomWide，
				//   而 InformationPanel 自身 size=(0,0)（内容子节点各自绝对定位），
				//   锚点算出来的宽度 = -24 被压成 1 个字符宽 ⇒ 文字每字一行竖排（玩家截图）。
				//   改为「TopLeft 锚点 + 每帧按背景 PanelTexture 的 rect 手动摆位」。
				lbl.AutowrapMode = TextServer.AutowrapMode.Off;
				lbl.AddThemeFontSizeOverride("font_size", 13);
				lbl.AddThemeConstantOverride("outline_size", 6);
				lbl.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 1f));
				lbl.AddThemeColorOverride("font_color", new Color(0.35f, 1f, 0.42f, 1f));
				panel.AddChild(lbl);
				lbl.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
			}

			// ★ v1.30.1：优先把 CD 行**插进图鉴正文的 VBox 里**（作为第一行，随正文排版，
			//   不遮挡「特点/图鉴故事」，也不会与底部「花费/冷却时间」重叠）。
			//   只有拿不到 VBox（异常面板）时才退回"按背景纹理绝对定位"的叠层方案。
			VBoxContainer flow = panel.GetNodeOrNull<VBoxContainer>("InformationNode/ScrollContainer/VBoxContainer");
			if (flow == null || !GodotObject.IsInstanceValid(flow))
			{
				flow = FindAlmanacFlowBox(panel);
			}
			if (flow != null && GodotObject.IsInstanceValid(flow))
			{
				try
				{
					if (lbl.GetParent() != flow)
					{
						Node oldParent = lbl.GetParent();
						if (oldParent != null && GodotObject.IsInstanceValid(oldParent)) { oldParent.RemoveChild(lbl); }
						flow.AddChild(lbl);
						flow.MoveChild(lbl, 0);
					}
				}
				catch { }
				lbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
				lbl.ClipText = false;
				lbl.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
				lbl.HorizontalAlignment = HorizontalAlignment.Left;
				lbl.VerticalAlignment = VerticalAlignment.Center;
				lbl.CustomMinimumSize = Vector2.Zero;
				lbl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
				lbl.AddThemeFontSizeOverride("font_size", 13);
				lbl.Text = AlmanacCdPrefix + text;
				lbl.Visible = true;
				return;
			}

			// ★ v1.30.1：按面板的**背景纹理**取真实可视区域（面板本体 size=0）。
			Control bg = FindAlmanacPanelBackground(panel);
			if (bg == null || !GodotObject.IsInstanceValid(bg) || bg.Size.X < 80f || bg.Size.Y < 120f)
			{
				lbl.Visible = false;   // 面板还没布局好 ⇒ 下帧再摆，绝不按 0 宽度硬排
				return;
			}
			string full = AlmanacCdPrefix + text;

			// 字号自适应：宽面板用 13，文本过长时逐级缩到 10，保证单行不溢出
			int fontSize = 13;
			try
			{
				Font f = lbl.GetThemeFont("font");
				if (f != null)
				{
					float avail = bg.Size.X - 28f;
					while (fontSize > 10)
					{
						float w = f.GetStringSize(full, HorizontalAlignment.Left, -1, fontSize).X;
						if (w <= avail) { break; }
						fontSize--;
					}
				}
			}
			catch { }
			lbl.AddThemeFontSizeOverride("font_size", fontSize);
			lbl.Text = full;
			lbl.Size = new Vector2(bg.Size.X - 24f, 34f);
			lbl.GlobalPosition = new Vector2(bg.GlobalPosition.X + 12f, bg.GlobalPosition.Y + bg.Size.Y - 86f);
			lbl.Visible = true;
		}
		catch { }
	}

	/// <summary>兜底：在面板里找第一个**可见 VBoxContainer**（图鉴正文的流式容器）当 CD 行容器。</summary>
	private static VBoxContainer FindAlmanacFlowBox(Node panel)
	{
		try
		{
			Godot.Collections.Array<Node> kids = panel.GetChildren();
			for (int i = 0; i < kids.Count; i++)
			{
				Node k = kids[i];
				if (k is VBoxContainer vb && GodotObject.IsInstanceValid(vb) && vb.IsVisibleInTree())
				{
					return vb;
				}
				if (k != null && GodotObject.IsInstanceValid(k))
				{
					VBoxContainer deep = FindAlmanacFlowBox(k);
					if (deep != null) { return deep; }
				}
			}
		}
		catch { }
		return null;
	}

	/// <summary>
	/// 图鉴面板的**真实可视背景**：`InformationPanel` 本体 size=(0,0)，但它的
	/// `PanelTexture`（面板底图）有真实 rect。依次尝试 PanelTexture / GroundTexture，
	/// 再退化为「任意一个尺寸够大的 TextureRect 子节点」。
	/// </summary>
	private static Control FindAlmanacPanelBackground(Control panel)
	{
		try
		{
			Control byName = panel.GetNodeOrNull<Control>("PanelTexture");
			if (byName != null && GodotObject.IsInstanceValid(byName) && byName.Size.X > 80f && byName.Size.Y > 120f)
			{
				return byName;
			}
			Godot.Collections.Array<Node> kids = panel.GetChildren();
			for (int i = 0; i < kids.Count; i++)
			{
				if (kids[i] is TextureRect tr && GodotObject.IsInstanceValid(tr)
					&& tr.Size.X > 80f && tr.Size.Y > 120f)
				{
					return tr;
				}
			}
		}
		catch { }
		return null;
	}

	/// <summary>
	/// 由详情面板当前的 packet 反查静态 CD 文本（多行用 ` · ` 连接）。
	/// 僵尸 → A/B 批静态表；其它（植物/障碍物）→ 植物侧静态表。
	/// </summary>
	private string BuildAlmanacCdText(InformationPanel panel)
	{
		try
		{
			TowerDefensePacketConfig cfg = panel.currentPacketConfig;
			if (cfg == null || !GodotObject.IsInstanceValid(cfg)) { return null; }
			TowerDefenseCharacterConfig cc = cfg.characterConfig;
			if (cc == null || !GodotObject.IsInstanceValid(cc)) { return null; }
			string charName = cc.name;
			if (string.IsNullOrEmpty(charName)) { return null; }
			string saveKey = null;
			try { saveKey = cfg.saveKey; } catch { }

			var lines = new System.Collections.Generic.List<(string Text, Color Color, double Total)>();
			bool isZombie = false;
			try { isZombie = (cc is TowerDefenseZombieConfig); } catch { }
			if (isZombie)
			{
				try { CollectAlmanacStaticCdA(charName, saveKey, lines); }
				catch (Exception ex) { WarnOnceZombie(ref _zbStaticAFault, "图鉴静态A", ex); }
				try { CollectAlmanacStaticCdB(charName, saveKey, lines); }
				catch (Exception ex) { WarnOnceZombie(ref _zbStaticBFault, "图鉴静态B", ex); }
				try { CollectAlmanacStaticCdC(charName, saveKey, lines); }
				catch (Exception ex) { WarnOnceZombie(ref _zbStaticCFault, "图鉴静态C", ex); }
				try { CollectAlmanacStaticCdD(charName, saveKey, lines); }
				catch (Exception ex) { WarnOnceZombie(ref _zbStaticDFault, "图鉴静态D", ex); }
			}
			else
			{
				try { CollectAlmanacStaticCdPlant(charName, saveKey, lines); }
				catch (Exception ex) { WarnOnceZombie(ref _plantStaticFault, "图鉴静态植物", ex); }
			}
			if (lines.Count == 0) { return null; }

			var sb = new System.Text.StringBuilder();
			int used = 0;
			for (int i = 0; i < lines.Count && used < AlmanacMaxRows; i++)
			{
				string t = lines[i].Text;
				if (string.IsNullOrEmpty(t)) { continue; }
				if (sb.Length > 0) { sb.Append("  ·  "); }
				sb.Append(t);
				used++;
			}
			return (sb.Length > 0) ? sb.ToString() : null;
		}
		catch { return null; }
	}

	private bool _zbStaticAFault;
	private bool _zbStaticBFault;
	private bool _plantStaticFault;

	// ---------------------------------------------------------------- 设置页开关
	/// <summary>
	/// 在 BattleOption 对话框里注入「显示冷却倒计时」开关（幂等）——**两列布局**：
	///   CenterContainer
	///   └── HBox「ModOptionColumns」（新建）
	///       ├── 原 VBoxContainer（血条开关等原列表，整体移入左列——原地不动会重叠）
	///       └── VBox「ModOptionColumn」（新列，内容顶部对齐）
	///           └── CheckBox「显示冷却倒计时」
	///
	/// 背景：BattleOption.cs 在 pck 里是 1 字节占位、只认识自己那几个 CheckBox，
	/// 而 ModLoader 资源管线只认 .tres/.res 配置类别、覆盖不了 Prefab/ 下的 .tscn ——
	/// 所以唯一可行的路是托管代码运行时创建节点 + 插件自己接管 toggled 信号。
	///
	/// reparent 安全性：BattleOption 的 plantHealthCheckBox 等字段是**对象引用**
	/// （元数据实查：F plantHealthCheckBox : CheckBox），赋值后与节点位置无关；
	/// 本注入在对话框 _Ready 之后执行，所以挪动原列表不会破坏游戏脚本。
	/// </summary>
	private void TryEnsureOptionCheckBox(Node optionRoot)
	{
		if (optionRoot == null || !GodotObject.IsInstanceValid(optionRoot))
		{
			return;
		}
		// ★ 2026-10-13：各开关已搬进**独立面板**（不再占用设置页的列）⇒ 幂等查找要在面板里做，
		//   否则每帧都找不到、会反复重建。（面板层名字 ModCdPanelLayer，内部列沿用旧名以便复用校准逻辑）
		// ★★ 修（用户实测："没看到 cd 面板按钮"）：**只能用"本 Mod 自己建的"东西判断是否已注入**！
		//   之前会退回 `optionRoot.FindChild(OptionColumnsName)` —— 那是共享组件建的**列容器**，
		//   时停 Mod 先注入时它就已经存在 ⇒ 这里误判为"已注入"直接 return，
		//   于是 CD 面板与那个常驻按钮**永远不会被创建**（正是实测现象）。
		Node cols = (_cdPanelBuilt && _cdPanelLayer != null && GodotObject.IsInstanceValid(_cdPanelLayer))
			? (Node)_cdPanelLayer
			: null;
		if (cols != null && GodotObject.IsInstanceValid(cols))
		{
			// 已注入：校准总开关 + 6 类功能开关的状态
			CheckBox exist = cols.FindChild(OptionCheckBoxName, true, false) as CheckBox;
			if (exist != null && GodotObject.IsInstanceValid(exist)
				&& exist.ButtonPressed != _enabled)
			{
				exist.SetPressedNoSignal(_enabled);
			}
			for (int i = 0; i < FeatureKeys.Length; i++)
			{
				CheckBox fe = cols.FindChild("ModFeatureCb" + i, true, false) as CheckBox;
				bool want = GetFeatureValue(i);
				if (fe != null && GodotObject.IsInstanceValid(fe) && fe.ButtonPressed != want)
				{
					fe.SetPressedNoSignal(want);
				}
			}
			// ★ v1.19.0：「只显示 ≥5 秒」独立开关（不是 10 类之一，单独校准）
			CheckBox existLongCb = cols.FindChild(OnlyLongCheckBoxName, true, false) as CheckBox;
			if (existLongCb != null && GodotObject.IsInstanceValid(existLongCb)
				&& existLongCb.ButtonPressed != _onlyLongTimers)
			{
				existLongCb.SetPressedNoSignal(_onlyLongTimers);
			}
			// ★ v1.26.0：「显示僵尸冷却」独立开关（同样单独校准）
			CheckBox existZbCb = cols.FindChild(ZombieCdCheckBoxName, true, false) as CheckBox;
			if (existZbCb != null && GodotObject.IsInstanceValid(existZbCb)
				&& existZbCb.ButtonPressed != _showZombieCd)
			{
				existZbCb.SetPressedNoSignal(_showZombieCd);
			}
			// ★ v1.27.0：「图鉴显示冷却」独立开关（同样单独校准）
			CheckBox existAlCb = cols.FindChild(AlmanacCdCheckBoxName, true, false) as CheckBox;
			if (existAlCb != null && GodotObject.IsInstanceValid(existAlCb)
				&& existAlCb.ButtonPressed != _showAlmanacCd)
			{
				existAlCb.SetPressedNoSignal(_showAlmanacCd);
			}
			// ★ v1.28.0：「僵尸显示加成」独立开关（同样单独校准）
			CheckBox existZbBoostCb = cols.FindChild(ZombieBoostCheckBoxName, true, false) as CheckBox;
			if (existZbBoostCb != null && GodotObject.IsInstanceValid(existZbBoostCb)
				&& existZbBoostCb.ButtonPressed != _showZombieBoost)
			{
				existZbBoostCb.SetPressedNoSignal(_showZombieBoost);
			}
			return;
		}

		CenterContainer center = optionRoot.GetNodeOrNull<CenterContainer>("CenterContainer");
		VBoxContainer vbox = optionRoot.GetNodeOrNull<VBoxContainer>("CenterContainer/VBoxContainer");
		if (center == null || vbox == null)
		{
			return;   // 对话框还没初始化完，下轮扫描再试
		}

		// ★ 2026-10-13（需求 5：多 Mod 兼容）—— 建列/搬原生列**交给共享组件**：
		//   它保证"谁先到谁建、后到者复用"，绝不重复搬移原生列，且列序按固定优先级排。
		//   （此前是本文件内联实现，时停 Mod 也各写一套 ⇒ 先后顺序不同就可能出现"列中列"。）
		VBoxContainer col1 = BattleOptionColumns.Ensure(optionRoot);
		if (col1 == null) { return; }   // 对话框还没 _Ready，下轮扫描再试

		// 署名/防冒用声明行（v1.15.4：移到**第三列最后一行**——用户要求）；
		// 在第 3 列组装完成后追加（见下方 col3.AddChild(sign)）。

		// 3) 第 2、3 列：**总开关 + 10 类功能开关**（v1.13.2：总开关从第 1 列移到第 2 列顶部，
		//    列间距调紧到 6，确保 5 行都能显示出来——此前第 2/3 列只显示 4 行）
		//    ★ 需求 5：同样改为共享组件"取或建"（列名固定 ⇒ 别的 Mod 建过就复用，不重复建）
		// ★★ 2026-10-13（用户要求："将cdmod的各项设置移到新建的面板中 触发按钮始终显示"）：
		//   **不再往战斗设置页加列**（原先 2 列 11 个开关把设置页撑成 5 列，原生设置被挤走、
		//   时停按钮被挤出屏幕外）。改为：开关全部填进独立面板内部的两列 ——
		//   变量名仍用 col2/col3，下面所有构件的代码**一行不用改**就自动填进面板。
		EnsureCdPanelShell(optionRoot);
		VBoxContainer col2 = _cdPanelCol2;
		VBoxContainer col3 = _cdPanelCol3;
		VBoxContainer col4 = _cdPanelCol4;
		if (col2 == null || col3 == null || col4 == null) { return; }

		CheckBox cb = new CheckBox();
		cb.Name = OptionCheckBoxName;
		cb.Text = "显示冷却倒计时";
		cb.Alignment = HorizontalAlignment.Center;
		cb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
		cb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		cb.AddThemeConstantOverride("outline_size", 5);
		cb.ButtonPressed = _enabled;
		cb.Connect("toggled", Callable.From(new Action<bool>(OnToggleChanged)));
		col2.AddChild(cb);     // 总开关（第 2 列顶部，v1.13.2）

		// ★ v1.19.0：「只显示 ≥5 秒」—— **优先级仅次于总开关**，紧挨着它显示。
		//   单独一个 CheckBox（不属于 10 类功能），这样它天然排在总开关下一行、
		//   又在所有分类开关之上，正好符合"优先级仅次于总开关"。
		CheckBox longCb = new CheckBox();
		longCb.Name = OnlyLongCheckBoxName;
		longCb.Text = "只显示 ≥5 秒";
		longCb.Alignment = HorizontalAlignment.Center;
		longCb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
		longCb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		longCb.AddThemeConstantOverride("outline_size", 5);
		longCb.ButtonPressed = _onlyLongTimers;
		longCb.Connect("toggled", Callable.From(new Action<bool>(OnOnlyLongChanged)));
		col2.AddChild(longCb);
		try
		{
			Label longSub = new Label();
			longSub.Name = OnlyLongCheckBoxName + "Sub";
			longSub.Text = "— 总时长低于 4.9 秒的计时不显示 —";
			longSub.HorizontalAlignment = HorizontalAlignment.Center;
			longSub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
			longSub.CustomMinimumSize = new Vector2(230f, 0f);
			longSub.AddThemeFontSizeOverride("font_size", 11);
			longSub.AddThemeColorOverride("font_color", new Color(0.78f, 0.86f, 0.95f, 1f));
			col2.AddChild(longSub);
		}
		catch { }

		string[] ftext = { "装填与核能", "障碍物消失", "障碍物血量", "生成计时", "角色计时器其他CD", "成长与充能", "产出倒计时", "战斗辅助", "等级与加速" };
		// v1.13.5：**显示顺序表**（用户要求："战斗辅助"与"生成计时"互换位置）——
		//   功能索引不变（文本/配置键/探针仍按原 idx），只调显示位次与列分配。
		// ★★ 2026-11-30：两列 → **三列**（超高修复）：前 5 个进中列(col3)，后 4 个进右列(col4)。
		int[] order = { 0, 1, 2, 7, 8, 5, 6, 3, 4 };   // v1.15.2：角色计时其他CD(4) 与 等级与加速(8) 互换位置
		for (int k = 0; k < order.Length; k++)
		{
			int idx = order[k];   // 捕获副本（for 循环变量共享，必须复制）
			CheckBox fcb = MakeFeatureCheckBox("ModFeatureCb" + idx, ftext[idx],
				GetFeatureValue(idx), idx);
			VBoxContainer target = (k < 5) ? col3 : col4;
			target.AddChild(fcb);
			// v1.15.2：为"说明型"开关加一行小字说明（战斗辅助 / 角色计时器其他CD / 等级与加速），
			//   文字多则自动换行（AutowrapMode + 限定宽度）。
			string subTxt = null;
			if (idx == 7) { subTxt = "— 咀嚼·消化·土豆雷·篮球·投石车·啃碑 —"; }
			else if (idx == 4) { subTxt = "— 开火·蓄力·张开·闭合·倒计时·销毁·布雷·放置·限时 —"; }
			else if (idx == 8) { subTxt = "— 加速·攻速·弹数·伤害·动画·加成buff —"; }
			if (subTxt != null)
			{
				Label sub = new Label();
				sub.Name = "ModFeatureCb" + idx + "Sub";
				sub.Text = subTxt;
				sub.HorizontalAlignment = HorizontalAlignment.Center;
				sub.MouseFilter = Control.MouseFilterEnum.Ignore;
				sub.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
				sub.AddThemeConstantOverride("outline_size", 4);
				sub.AddThemeFontSizeOverride("font_size", 11);
				sub.AddThemeColorOverride("font_color", new Color(0.85f, 0.85f, 0.85f, 1f));
				sub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
				sub.CustomMinimumSize = new Vector2(230f, 0f);
				target.AddChild(sub);
			}
		}

		// ★★ v1.28.0（用户要求）：「显示僵尸冷却」移到**第 3 个位置**（紧跟「只显示 ≥5 秒」），
		//   与 mod.json.settings 的顺序 1 enabled / 2 only_long_timers / **3 showZombieCd** 对齐；
		//   「僵尸显示加成」紧跟其后（第 4 个），两者成对好找。
		//   ⇒ 第 2 列前 4 行 = 总开关 / 只显示≥5秒（+小字）/ 显示僵尸冷却（+小字）/ 僵尸显示加成（+小字）
		AppendZombieCdControls(col2);
		AppendZombieBoostControls(col2);

		// ★ v1.27.0：「图鉴显示冷却」—— 只管图鉴/详情面板的静态叠加。
		// ★ 2026-11-30：移到**第 1 列**（和总开关/僵尸开关这些"显示类"放一起，三列高度更均衡）。
		AppendAlmanacCdControls(col2);

		// ★ v1.15.4：署名/防冒用行放在**最后一列的最后一行**（用户要求；原在第 1 列游戏列表下方）
		Label sign = new Label();
		sign.Name = OptionAuthorLabelName;
		sign.Text = "apple1949开发中 请勿冒用发布！";
		sign.HorizontalAlignment = HorizontalAlignment.Center;
		sign.MouseFilter = Control.MouseFilterEnum.Ignore;
		sign.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		sign.AddThemeConstantOverride("outline_size", 5);
		sign.AddThemeFontSizeOverride("font_size", 14);
		col4.AddChild(sign);

		// ★★ 2026-10-13（用户要求）：开关已在独立面板里 ⇒ 这里只做两件事：
		//   ① 列序归位（原生列 / 位置编辑器列 / mod 按钮列）
		//   ② 在 mod 按钮列放一个**常驻**的「冷却开关」按钮，点击开/关面板（与时停面板按钮并排）
		BattleOptionColumns.NormalizeOrder(optionRoot);

		try
		{
			VBoxContainer modCol = BattleOptionColumns.GetOrCreateColumn(optionRoot,
				BattleOptionColumns.TimeStopColName, BattleOptionColumns.TimeStopColMinWidth);
			if (modCol != null && GodotObject.IsInstanceValid(modCol)
				&& modCol.FindChild(CdToggleBtnName, true, false) == null)
			{
				Button tb = new Button();
				tb.Name = CdToggleBtnName;
				tb.Text = "CD开关设置面板";   // ★ 用户要求改的名字   // ★ 用户要求改的名字
				tb.TooltipText = "打开/关闭「冷却倒计时 · 开关」面板（显示时游戏暂停，关闭后自动恢复）。";
				tb.AddThemeFontSizeOverride("font_size", 14);
				tb.CustomMinimumSize = new Vector2(0f, 40f);
				tb.ProcessMode = Node.ProcessModeEnum.Always;
				BattleOptionColumns.ApplyDarkButtonStyle(tb);   // ★ 用户要求：按钮颜色加深（守候补建这条才是实际生效的）
				tb.Pressed += () =>
				{
					try
					{
						// 以图层实际状态取反，避免标志位与实际不同步（导致"点一次后再也打不开"）
						bool cur = (_cdPanelLayer != null && GodotObject.IsInstanceValid(_cdPanelLayer)) && _cdPanelLayer.Visible;
						SetCdPanelVisible(!cur);
						// ★ 用户要求：面板打开时顺手收起战斗设置页 —— 它自己也压着 Paused，
						//   不收起来的话"关闭面板"后游戏仍然是暂停的（用户实测反馈）。
						if (!cur) { BattleOptionColumns.DismissDialog(optionRoot); }   // 收起设置页（共享工具）
					}
					catch { }
				};
				modCol.AddChild(tb);
				Info("战斗设置页已放「冷却开关」按钮（各 CD 开关在面板里）。");
			}
		}
		catch { }

		if (!_checkBoxReadyReported)
		{
			_checkBoxReadyReported = true;
			Info("CD 开关面板已就绪（11 项 + 总开关 + 只显示≥5秒）。");
		}
	}

	// ─────────────────────────────────────────────────────────────────────────────
	// ★★ 2026-10-13：CD 开关**独立面板**（用户要求）
	//   · 触发按钮常驻显示、与时停面板按钮同一列；
	//   · 面板显示时**暂停游戏但不显示游戏的暂停界面**（与呼出战斗设置页同效果）；
	//   · 关闭面板**自动解除**并还原（含"关闭前面板所在对话框本来就有暂停"的情况）。
	// ─────────────────────────────────────────────────────────────────────────────
	private const string CdToggleBtnName = "ModCdToggleBtn";
	private CanvasLayer _cdPanelLayer;
	private VBoxContainer _cdPanelCol2;
	private VBoxContainer _cdPanelCol3;
	private VBoxContainer _cdPanelCol4;   // ★ 2026-11-30：三列布局的第 3 列（右列）
	private bool _cdPanelBuilt;
	private bool _cdPanelVisible;
	private bool _cdPauseSaved;
	private bool _cdSavedPaused;
	private double _cdSavedTimeScale = 1.0;

	/// <summary>建面板外壳（只建一次）：CanvasLayer + 遮罩 + 居中面板 + 两列 + 关闭按钮。</summary>
	private void EnsureCdPanelShell(Node optionRoot)
	{
		try
		{
			if (_cdPanelBuilt && _cdPanelLayer != null && GodotObject.IsInstanceValid(_cdPanelLayer)) { return; }
			SceneTree tree = (_tree != null && GodotObject.IsInstanceValid(_tree)) ? _tree : optionRoot?.GetTree();
			if (tree == null || tree.Root == null) { return; }

			CanvasLayer layer = new CanvasLayer();
			layer.Name = "ModCdPanelLayer";
			layer.Layer = 150;                                   // 与时停面板同层，都在对话框之上
			layer.ProcessMode = Node.ProcessModeEnum.Always;      // ★ 暂停树下仍可点
			tree.Root.AddChild(layer, false, Node.InternalMode.Disabled);

			ColorRect dim = new ColorRect();
			dim.Color = new Color(0f, 0f, 0f, 0.35f);
			dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
			dim.MouseFilter = Control.MouseFilterEnum.Ignore;     // 只负责压暗；点击交给下面的遮罩按钮
			layer.AddChild(dim, false, Node.InternalMode.Disabled);

			// ★★ 2026-11-30：全屏透明遮罩按钮 —— 点面板外任意处也能关（玩家找不到关闭按钮时的兜底）
			Button backdrop = new Button();
			backdrop.Name = "ModCdPanelBackdrop";
			backdrop.Flat = true;
			backdrop.FocusMode = Control.FocusModeEnum.None;
			backdrop.Text = "";
			backdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
			backdrop.MouseFilter = Control.MouseFilterEnum.Stop;
			backdrop.ProcessMode = Node.ProcessModeEnum.Always;
			StyleInvisibleButton(backdrop);
			backdrop.Pressed += () => { try { SetCdPanelVisible(false); } catch { } };
			layer.AddChild(backdrop, false, Node.InternalMode.Disabled);
			layer.MoveChild(backdrop, 1);    // 在压暗层之上、面板之下

			CenterContainer center = new CenterContainer();
			center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
			center.MouseFilter = Control.MouseFilterEnum.Ignore;
			layer.AddChild(center, false, Node.InternalMode.Disabled);

			// ★★ 2026-11-30（玩家反馈「导入更新后设置界面看不到关闭按钮」）：
			//   原「两列 + 底部关闭」在逻辑视口 1333×600 里内容高 691px（左列 9 行 + 4 条小字、
			//   右列 6 行），CenterContainer 一旦超高就不再居中 —— 标题被顶到屏幕最上沿、
			//   底部「关闭」被推到视口外（实机实测 rect y=971.7 > 窗口高 864）。
			//   修复三点：
			//     ① 内容改**三列**：实测最高一列约 390 逻辑px、整块面板约 398 逻辑px，600 高的视口放得下；
			//     ② 「关闭」移到**标题栏右上角**（与本工作区其它 Mod 面板同一套观感），
			//        以后再往面板里加开关也不会把它挤出屏幕；
			//     ③ 再加一层全屏透明遮罩按钮：点面板外任意处也能关（关闭按钮的兜底）。
			PanelContainer panel = new PanelContainer();
			panel.CustomMinimumSize = new Vector2(780f, 0f);
			panel.MouseFilter = Control.MouseFilterEnum.Stop;     // ★ 面板本体吃掉点击 ⇒ 不会穿透到遮罩被误关
			center.AddChild(panel, false, Node.InternalMode.Disabled);

			VBoxContainer box = new VBoxContainer();
			box.AddThemeConstantOverride("separation", 6);
			panel.AddChild(box, false, Node.InternalMode.Disabled);

			HBoxContainer head = new HBoxContainer();
			head.Name = "ModCdPanelHeader";
			head.AddThemeConstantOverride("separation", 8);
			box.AddChild(head);

			Label title = new Label();
			title.Name = "ModCdPanelTitle";
			title.Text = "冷却倒计时 · 开关";
			title.HorizontalAlignment = HorizontalAlignment.Center;
			title.VerticalAlignment = VerticalAlignment.Center;
			title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			title.AddThemeFontSizeOverride("font_size", 18);
			title.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 1f));
			title.AddThemeConstantOverride("outline_size", 5);
			head.AddChild(title);

			Button close = new Button();
			close.Name = "ModCdPanelClose";
			close.Text = "关闭";
			close.CustomMinimumSize = new Vector2(72f, 34f);
			close.ProcessMode = Node.ProcessModeEnum.Always;
			BattleOptionColumns.ApplyDarkButtonStyle(close);
			close.Pressed += () => { try { SetCdPanelVisible(false); } catch { } };
			head.AddChild(close);

			HBoxContainer cols = new HBoxContainer();
			cols.Name = OptionColumnsName;     // 沿用旧名 ⇒ 上面那段"幂等校准"逻辑照旧可用
			cols.AddThemeConstantOverride("separation", 24);
			cols.Alignment = BoxContainer.AlignmentMode.Center;
			cols.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			box.AddChild(cols);
			VBoxContainer c2 = new VBoxContainer();   // 第 1 列：总开关 / 只显示≥5秒 / 僵尸冷却 / 僵尸加成 / 图鉴
			c2.AddThemeConstantOverride("separation", 4);
			cols.AddChild(c2);
			VBoxContainer c3 = new VBoxContainer();   // 第 2 列：9 类功能开关 前 5 个
			c3.AddThemeConstantOverride("separation", 4);
			cols.AddChild(c3);
			VBoxContainer c4 = new VBoxContainer();   // 第 3 列：9 类功能开关 后 4 个 + 署名
			c4.AddThemeConstantOverride("separation", 4);
			cols.AddChild(c4);
			_cdPanelCol2 = c2;
			_cdPanelCol3 = c3;
			_cdPanelCol4 = c4;

			layer.Visible = false;
			_cdPanelLayer = layer;
			_cdPanelBuilt = true;
		}
		catch { }
	}

	/// <summary>
	/// 把 Button 的所有状态样式清空 ⇒ 全屏遮罩按钮不画任何背景（悬浮/按下都不亮），只负责接点击。
	/// 与 `PosEditorRow.StyleInvisible` 同款；本文件不链接那个组件，故内联一份。
	/// </summary>
	private static void StyleInvisibleButton(Button b)
	{
		try
		{
			if (b == null || !GodotObject.IsInstanceValid(b)) { return; }
			StyleBoxEmpty empty = new StyleBoxEmpty();
			b.AddThemeStyleboxOverride("normal", empty);
			b.AddThemeStyleboxOverride("hover", empty);
			b.AddThemeStyleboxOverride("pressed", empty);
			b.AddThemeStyleboxOverride("focus", empty);
			b.AddThemeStyleboxOverride("disabled", empty);
		}
		catch { }
	}

	/// <summary>显示/隐藏 CD 面板；显示=暂停（无暂停界面），隐藏=自动解除并还原。</summary>
	private void SetCdPanelVisible(bool visible)
	{
		try
		{
			if (visible && (!_cdPanelBuilt || _cdPanelLayer == null || !GodotObject.IsInstanceValid(_cdPanelLayer)))
			{
				EnsureCdPanelShell(null);
			}
			if (_cdPanelLayer == null || !GodotObject.IsInstanceValid(_cdPanelLayer)) { return; }
			// ★★ 2026-10-13（用户实测："第一次打开 cd 面板貌似会显示空面板"）：
			//   内容原来靠 30 帧一次的守候补 ⇒ 第一次打开必然是空的 ✗。
			//   现在**显示之前先确保内容在**。
			if (visible) { EnsureCdPanelContent(); }
			// ★ 修（用户实测："CD 面板就显示了一次，点了一次后面就看不到了"）：
			//   面板层可能与树脱钩（场景切换/被回收）⇒ 重新挂回根，再把可见性以**图层实际状态**为准。
			try
			{
				if (!_cdPanelLayer.IsInsideTree())
				{
					Node rt = (_tree != null && GodotObject.IsInstanceValid(_tree)) ? _tree.Root : null;
					if (rt != null)
					{
						_cdPanelLayer.GetParent()?.RemoveChild(_cdPanelLayer);
						rt.AddChild(_cdPanelLayer, false, Node.InternalMode.Disabled);
						Info("CD 面板已重新挂回场景根。");
					}
				}
			}
			catch { }
			_cdPanelLayer.Visible = visible;
			_cdPanelVisible = _cdPanelLayer.Visible;
			if (visible) { PauseWhileCdPanel(); }
			else
			{
				ResumeAfterCdPanel();
				// ★★ 2026-10-13（用户实测"关掉还是没解除暂停"）：设置页自己也压着 Paused，
				//   若它已经不在了，就**硬解除**（没有别的东西需要这个暂停了）。
				try
				{
					Node rt = (_tree != null && GodotObject.IsInstanceValid(_tree)) ? _tree.Root : null;
					bool dialogOpen = rt != null && rt.FindChild("BattleOption", true, false) != null;
					if (!dialogOpen && _tree != null && GodotObject.IsInstanceValid(_tree))
					{
						_tree.Paused = false;
						Engine.TimeScale = 1.0;
						Info("已解除暂停（设置页已收起）。");
					}
				}
				catch { }
			}
		}
		catch { }
	}


	/// <summary>
	/// ★★ 2026-10-13（用户实测："CD 面板显示了，但没内容"）：
	///   面板外壳（标题 + 关闭）建出来了，里面的开关却一个没有 —— 说明**填内容那段代码没落到面板那两列上**
	///   （早退/列引用为空都可能）。这里**独立地、幂等地**把内容填进面板内部两列：
	///   总开关 + 只显示≥5秒 + 10 类功能开关（复用原有构件与信号处理）。
	/// </summary>
	private void EnsureCdPanelContent()
	{
		try
		{
			if (!_cdPanelBuilt || _cdPanelLayer == null || !GodotObject.IsInstanceValid(_cdPanelLayer)) { return; }
			VBoxContainer c2 = _cdPanelCol2;
			VBoxContainer c3 = _cdPanelCol3;
			VBoxContainer c4 = _cdPanelCol4;
			if (c2 == null || !GodotObject.IsInstanceValid(c2)) { return; }
			if (c2.FindChild(OptionCheckBoxName, true, false) != null) { return; }   // 已有 ⇒ 幂等

			CheckBox cb = new CheckBox();
			cb.Name = OptionCheckBoxName;
			cb.Text = "显示冷却倒计时";
			cb.Alignment = HorizontalAlignment.Center;
			cb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
			cb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
			cb.AddThemeConstantOverride("outline_size", 5);
			cb.ButtonPressed = _enabled;
			cb.Connect("toggled", Callable.From(new Action<bool>(OnToggleChanged)));
			c2.AddChild(cb);

			CheckBox longCb = new CheckBox();
			longCb.Name = OnlyLongCheckBoxName;
			longCb.Text = "只显示 ≥5 秒";
			longCb.Alignment = HorizontalAlignment.Center;
			longCb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
			longCb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
			longCb.AddThemeConstantOverride("outline_size", 5);
			longCb.ButtonPressed = _onlyLongTimers;
			longCb.Connect("toggled", Callable.From(new Action<bool>(OnOnlyLongChanged)));
			c2.AddChild(longCb);

			// ★★ v1.28.0：与主建路径同序 —— 第 3 个位置「显示僵尸冷却」+ 第 4 个「僵尸显示加成」
			AppendZombieCdControls(c2);
			AppendZombieBoostControls(c2);

			string[] ftext = { "装填与核能", "障碍物消失", "障碍物血量", "生成计时", "角色计时器其他CD", "成长与充能", "产出倒计时", "战斗辅助", "等级与加速" };
			int[] order = { 0, 1, 2, 7, 8, 5, 6, 3, 4 };
			VBoxContainer mid = (c3 != null && GodotObject.IsInstanceValid(c3)) ? c3 : c2;
			VBoxContainer right = (c4 != null && GodotObject.IsInstanceValid(c4)) ? c4 : mid;
			for (int k = 0; k < order.Length; k++)
			{
				int idx = order[k];
				CheckBox fcb = MakeFeatureCheckBox("ModFeatureCb" + idx, ftext[idx], GetFeatureValue(idx), idx);
				((k < 5) ? mid : right).AddChild(fcb);
			}
			// ★ v1.27.0：「图鉴显示冷却」；★ 2026-11-30：随主建路径一起挪到第 1 列
			AppendAlmanacCdControls(c2);
			Info("CD 面板内容已补齐（总开关 + 只显示≥5秒 + 显示僵尸冷却 + 僵尸显示加成 + 9 类开关 + 图鉴显示冷却）。");
		}
		catch (Exception ex) { Warn("填 CD 面板内容异常（已吞）：" + ex.Message); }
	}

	/// <summary>★ CD 面板按钮的独立守候（每 30 帧）：有对话框就确保按钮在。</summary>
	private static ulong _cdBtnEnsureFrame;

	private void EnsureCdButtonOnly()
	{
		try
		{
			Node root = (_tree != null && GodotObject.IsInstanceValid(_tree)) ? _tree.Root : null;
			if (root == null) { return; }
			Node dlg = root.FindChild("BattleOption", true, false);
			if (dlg == null || !GodotObject.IsInstanceValid(dlg)) { return; }
			VBoxContainer modCol = BattleOptionColumns.GetOrCreateColumn(dlg,
				BattleOptionColumns.TimeStopColName, BattleOptionColumns.TimeStopColMinWidth);
			if (modCol == null || !GodotObject.IsInstanceValid(modCol)) { return; }
			EnsureCdPanelContent();   // ★ 顺手保证面板里有内容（用户实测：面板空壳）
			if (modCol.FindChild(CdToggleBtnName, true, false) != null) { return; }
			Button tb = new Button();
			tb.Name = CdToggleBtnName;
			tb.Text = "CD开关设置面板";   // ★ 用户要求改的名字
			tb.TooltipText = "打开/关闭「冷却倒计时 · 开关」面板（显示时游戏暂停，关闭后自动恢复）。";
			tb.AddThemeFontSizeOverride("font_size", 14);
			tb.CustomMinimumSize = new Vector2(0f, 40f);
			tb.ProcessMode = Node.ProcessModeEnum.Always;
			BattleOptionColumns.ApplyDarkButtonStyle(tb);   // ★ 用户要求：按钮颜色加深
			Node dlgRef = dlg;
			tb.Pressed += () =>
			{
				try
				{
					bool cur = (_cdPanelLayer != null && GodotObject.IsInstanceValid(_cdPanelLayer)) && _cdPanelLayer.Visible;
					SetCdPanelVisible(!cur);
					if (!cur) { BattleOptionColumns.DismissDialog(dlgRef); }
				}
				catch { }
			};
			modCol.AddChild(tb);
			BattleOptionColumns.NormalizeOrder(dlg);
			Info("守候补上「CD设置面板」按钮。");
		}
		catch { }
	}

	/// <summary>★ 每帧维持 CD 面板的暂停（与时停面板同款）——只设一次会被别处改回去。</summary>
	private void MaintainCdPanelPause()
	{
		try
		{
			if (!_cdPanelVisible || !_cdPauseSaved) { return; }
			if (_tree == null || !GodotObject.IsInstanceValid(_tree)) { return; }
			if (!_tree.Paused) { _tree.Paused = true; }
			if (Engine.TimeScale != 1.0) { Engine.TimeScale = 1.0; }
		}
		catch { }
	}

	private void PauseWhileCdPanel()
	{
		try
		{
			if (_cdPauseSaved) { return; }
			if (_tree == null || !GodotObject.IsInstanceValid(_tree)) { return; }
			_cdSavedPaused = _tree.Paused;
			_cdSavedTimeScale = Engine.TimeScale;
			_cdPauseSaved = true;
			Engine.TimeScale = 1.0;
			_tree.Paused = true;
		}
		catch { }
	}

	private void ResumeAfterCdPanel()
	{
		try
		{
			if (!_cdPauseSaved) { return; }
			_cdPauseSaved = false;
			if (_tree == null || !GodotObject.IsInstanceValid(_tree)) { return; }
			Engine.TimeScale = _cdSavedTimeScale;
			_tree.Paused = _cdSavedPaused;
		}
		catch { }
	}

	private void OnToggleChanged(bool on)
	{
		try
		{
			_enabled = on;
			// ★ v1.24.0：**必须同时写宿主配置**（键 enabled，mod.json 已声明）——
			//   否则重进关卡/配置变更时 RefreshSwitches 会把它还原成配置页的值。
			PersistSwitch(HostKeyEnabled, on);
			Info("倒计时显示已切换为：" + (_enabled ? "开" : "关"));
		}
		catch (Exception ex)
		{
			Warn("开关切换处理异常（已吞）：" + ex.Message);
		}
	}

	// ---------------------------------------------------------------- 6 类功能开关

	/// <summary>
	/// "猫窝加成"落点探针（v1.11.1）：对**猫尾草类**植物（`config.physiqueTypeFlags` 含 256——
	/// 豌豆猫/猫尾草/卷心菜尾/僵尸猫尾草等 17 种，全库扫描定案），监控所有候选加速字段：
	/// 发射间隔/基准间隔/发射时间缩放/攻击间隔/**动画 _timeScale（cadence 节奏最可能在这）**。
	/// 任一变化即打日志（含前后值）——用于找出"攻速翻倍"究竟改在哪个字段。
	/// </summary>
	private void ProbeCatBoostFields(TowerDefenseCharacter character, string charName)
	{
		try
		{
			object cfg = character.config;
			if (cfg == null)
			{
				return;
			}
			// v1.11.5 回退：**不再对所有角色记录**（v1.11.4 的"全角色覆盖"引入误报——
			//   动画基准速度天生各异，僵尸等被误判为"加速"）。动画显示只对猫尾草类（探针里记录）。
			FieldInfo fFl = FindFieldAlong(cfg.GetType(), "physiqueTypeFlags");
			if (fFl == null || fFl.GetValue(cfg) == null)
			{
				return;
			}
			if ((Convert.ToInt32(fFl.GetValue(cfg)) & 256) == 0)
			{
				return;   // 非猫尾草类，跳过
			}
			ComponentManager cmP = character.componentManager;
			if (cmP == null)
			{
				return;
			}
			double[] now = new double[5];
			now[0] = -1; now[1] = -1; now[2] = -1; now[3] = -1; now[4] = -1;
			FireComponent fcP = FindComponentOfType<FireComponent>(cmP);
			if (fcP != null)
			{
				try
				{
					object v0 = ReadMember(fcP, _fFireInterval, "fireInterval");
					object v1 = ReadMember(fcP, _fFireIntervalBase, "fireIntervalBase");
					object v2 = ReadMember(fcP, _fFireTimeScale, "timeScale");
					if (v0 != null) { now[0] = Convert.ToDouble(v0); }
					if (v1 != null) { now[1] = Convert.ToDouble(v1); }
					if (v2 != null) { now[2] = Convert.ToDouble(v2); }
				}
				catch { }
			}
			AttackComponent acP = FindComponentOfType<AttackComponent>(cmP);
			if (acP != null)
			{
				object vAtk = ReadMember(acP, _fAtkInterval, "attackInterval");
				if (vAtk != null) { now[3] = Convert.ToDouble(vAtk); }
			}
			AdobeAnimateSprite spP = FindSpriteOf(character);
			if (spP != null && _fSpriteTimeScale != null && _fSpriteTimeScale.GetValue(spP) != null)
			{
				now[4] = Convert.ToDouble(_fSpriteTimeScale.GetValue(spP));
			}
			string key = charName ?? "?";
			// v1.11.3：把当前动画时间缩放存起来供显示（猫窝加成的真实落点）
			_catAnimTs[key] = now[4];
			double[] old;
			if (_catProbe.TryGetValue(key, out old))
			{
				bool changed = false;
				for (int i = 0; i < 5; i++)
				{
					if (System.Math.Abs(now[i] - old[i]) > 0.001)
					{
						changed = true;
					}
				}
				if (changed && _catProbeReported.Add(key))
				{
					Info("猫窝探针[" + key + "] 变化：间隔 " + old[0].ToString("0.###") + "→"
						+ now[0].ToString("0.###") + "｜基准 " + old[1].ToString("0.###") + "→"
						+ now[1].ToString("0.###") + "｜发射ts " + old[2].ToString("0.###") + "→"
						+ now[2].ToString("0.###") + "｜攻击间隔 " + old[3].ToString("0.###") + "→"
						+ now[3].ToString("0.###") + "｜动画ts " + old[4].ToString("0.###") + "→"
						+ now[4].ToString("0.###"));
				}
			}
			else
			{
				_catProbe[key] = now;
			}

			// ★ v1.11.2：**实测发射周期**——字段全不变 ⇒ 加速很可能是"发射那一刻的瞬时计算"，
			//   唯一可靠办法是**测量真实节奏**：监控 FireComponent.timer 的"归零"事件
			//   （timer 从 0 涨到间隔后发射并归零），归零间隔 = 实际发射周期。
			//   猫窝加速生效时，该周期应从 1.5 掉到 0.75 ⇒ 据此显示"攻速 +N%"。
			try
			{
				if (fcP != null)
				{
					object tNowObj = ReadMember(fcP, _fFireTimer, "timer");
					if (tNowObj != null)
					{
						double tNow = Convert.ToDouble(tNowObj);
						double tLast;
						if (_catTimerLast.TryGetValue(key, out tLast))
						{
							if (tNow < tLast - 0.01)   // 归零 = 刚发射完一次
							{
								ulong nowMs = Godot.Time.GetTicksMsec();
								ulong lastZero;
								if (_catLastZeroMs.TryGetValue(key, out lastZero) && nowMs > lastZero)
								{
									double period = (nowMs - lastZero) / 1000.0;
									_catPeriod[key] = period;
									double prevPeriod;
									if (_catPeriodLast.TryGetValue(key, out prevPeriod))
									{
										if (System.Math.Abs(period - prevPeriod) > 0.03
											&& _catPeriodReported.Add(key + "|" + period.ToString("0.0")))
										{
											// v1.11.3：周期日志关闭（探针已定案"动画提速"为真实落点），数据仅内部保留
										}
									}
									else
									{
										// 首次：仅记录，不打日志
										_catPeriodReported.Add(key);
									}
									_catPeriodLast[key] = period;
								}
								_catLastZeroMs[key] = nowMs;
							}
						}
						_catTimerLast[key] = tNow;
					}
				}
			}
			catch { }
		}
		catch { }
	}

	/// <summary>
	/// 在节点子树里找第一个 AdobeAnimateSprite（动画精灵）。
	/// ★ v1.11.5：**限制查找深度（3 层）**——否则"猫窝包裹植物"时会把**里面植物**的精灵
	/// 当成猫窝自己的（导致猫窝也显示"动画 ×N"，实测两行重复）。
	/// </summary>
	private AdobeAnimateSprite FindSpriteOf(Node n)
	{
		return FindSpriteOfDepth(n, 0);
	}

	private AdobeAnimateSprite FindSpriteOfDepth(Node n, int depth)
	{
		try
		{
			if (n is AdobeAnimateSprite sp)
			{
				return sp;
			}
			if (depth >= 3)
			{
				return null;
			}
			Godot.Collections.Array<Node> kids = n.GetChildren();
			for (int i = 0; i < kids.Count; i++)
			{
				AdobeAnimateSprite r = FindSpriteOfDepth(kids[i], depth + 1);
				if (r != null)
				{
					return r;
				}
			}
		}
		catch { }
		return null;
	}

	/// <summary>造一个功能开关（样式与总开关一致，字号略小）。</summary>
	private CheckBox MakeFeatureCheckBox(string nodeName, string text, bool initial, int idx)
	{
		CheckBox fcb = new CheckBox();
		fcb.Name = nodeName;
		fcb.Text = text;
		fcb.Alignment = HorizontalAlignment.Center;
		fcb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
		fcb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		fcb.AddThemeConstantOverride("outline_size", 5);
		fcb.AddThemeFontSizeOverride("font_size", 14);
		fcb.ButtonPressed = initial;
		fcb.Connect("toggled", Callable.From(new Action<bool>(on => OnFeatureToggleChanged(idx, on))));
		return fcb;
	}

	// ---------------------------------------------------------------- v1.26.0 僵尸冷却开关（UI）

	/// <summary>造「显示僵尸冷却」勾选框。样式与 9 类功能开关一致（v1.26.0）。</summary>
	private CheckBox MakeZombieCdCheckBox()
	{
		CheckBox cb = new CheckBox();
		cb.Name = ZombieCdCheckBoxName;
		cb.Text = "显示僵尸冷却";
		cb.Alignment = HorizontalAlignment.Center;
		cb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
		cb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		cb.AddThemeConstantOverride("outline_size", 5);
		cb.AddThemeFontSizeOverride("font_size", 14);
		cb.ButtonPressed = _showZombieCd;   // ★ 先设状态再连信号 ⇒ 不会触发一次回调
		cb.Connect("toggled", Callable.From(new Action<bool>(OnZombieCdChanged)));
		return cb;
	}

	/// <summary>「显示僵尸冷却」下面的说明小字（举几个例子，方便玩家知道这个开关管什么）。</summary>
	private Label MakeZombieCdSubLabel()
	{
		Label sub = new Label();
		sub.Name = ZombieCdCheckBoxName + "Sub";
		sub.Text = "— 毁灭菇爆炸·火爆辣椒自燃·天使复活·磁力开启 等僵尸专属计时 —";
		sub.HorizontalAlignment = HorizontalAlignment.Center;
		sub.MouseFilter = Control.MouseFilterEnum.Ignore;
		sub.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		sub.AddThemeConstantOverride("outline_size", 4);
		sub.AddThemeFontSizeOverride("font_size", 11);
		sub.AddThemeColorOverride("font_color", new Color(0.85f, 0.85f, 0.85f, 1f));
		sub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		sub.CustomMinimumSize = new Vector2(230f, 0f);
		return sub;
	}

	/// <summary>
	/// 把「显示僵尸冷却」勾选框 + 说明小字追加到指定列。
	/// **两个建面板的地方都要调**（TryEnsureOptionCheckBox 内的主建路径 / EnsureCdPanelContent 守候补全路径），
	/// 否则用户实测会出现"面板里有 9 类开关但没有僵尸开关"的半成品状态。
	/// </summary>
	private void AppendZombieCdControls(VBoxContainer target)
	{
		try
		{
			if (target == null || !GodotObject.IsInstanceValid(target)) { return; }
			if (target.FindChild(ZombieCdCheckBoxName, false, false) != null) { return; }   // 幂等
			target.AddChild(MakeZombieCdCheckBox());
			try { target.AddChild(MakeZombieCdSubLabel()); } catch { }
		}
		catch (Exception ex)
		{
			Warn("追加「显示僵尸冷却」控件异常（已吞）：" + ex.Message);
		}
	}

	// ---------------------------------------------------------------- v1.28.0 僵尸加成开关（UI）

	/// <summary>造「僵尸显示加成」勾选框（v1.28.0，默认**不勾**）。</summary>
	private CheckBox MakeZombieBoostCheckBox()
	{
		CheckBox cb = new CheckBox();
		cb.Name = ZombieBoostCheckBoxName;
		cb.Text = "僵尸显示加成";
		cb.Alignment = HorizontalAlignment.Center;
		cb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
		cb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		cb.AddThemeConstantOverride("outline_size", 5);
		cb.AddThemeFontSizeOverride("font_size", 14);
		cb.ButtonPressed = _showZombieBoost;
		cb.Connect("toggled", Callable.From(new Action<bool>(OnZombieBoostChanged)));
		return cb;
	}

	/// <summary>「僵尸显示加成」下面的说明小字（把"默认关是正常状态"讲清楚）。</summary>
	private Label MakeZombieBoostSubLabel()
	{
		Label sub = new Label();
		sub.Name = ZombieBoostCheckBoxName + "Sub";
		sub.Text = "— 默认关：僵尸的加速/攻速来自配置设计，不是加成 —";
		sub.HorizontalAlignment = HorizontalAlignment.Center;
		sub.MouseFilter = Control.MouseFilterEnum.Ignore;
		sub.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		sub.AddThemeConstantOverride("outline_size", 4);
		sub.AddThemeFontSizeOverride("font_size", 11);
		sub.AddThemeColorOverride("font_color", new Color(0.85f, 0.85f, 0.85f, 1f));
		sub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		sub.CustomMinimumSize = new Vector2(230f, 0f);
		return sub;
	}

	/// <summary>把「僵尸显示加成」勾选框 + 说明追加到目标列（两个建面板路径都调，幂等）。</summary>
	private void AppendZombieBoostControls(VBoxContainer target)
	{
		try
		{
			if (target == null || !GodotObject.IsInstanceValid(target)) { return; }
			if (target.FindChild(ZombieBoostCheckBoxName, false, false) != null) { return; }
			target.AddChild(MakeZombieBoostCheckBox());
			try { target.AddChild(MakeZombieBoostSubLabel()); } catch { }
		}
		catch (Exception ex)
		{
			Warn("追加「僵尸显示加成」控件异常（已吞）：" + ex.Message);
		}
	}

	/// <summary>
	/// 「僵尸显示加成」切换：三处同步 + 立即生效（下一帧扫描即按新值出/收行）。
	/// 默认 **false**：僵尸不显示「加速/攻速/伤害/加成」——这是 v1.27.0 起修正误显示后的**正常状态**。
	/// </summary>
	private void OnZombieBoostChanged(bool on)
	{
		try
		{
			_showZombieBoost = on;
			PersistSwitch(HostKeyZombieBoost, on);
			Info("开关[僵尸显示加成] → " + (on ? "开（僵尸会显示加速/攻速/伤害/加成行）" : "关（正常状态：僵尸不显示加成）")
				+ "；已落盘 " + HostKeyZombieBoost + "=" + (on ? "true" : "false")
				+ "（cfg 键 " + ZombieBoostCfgKey + " 同步写入）");
		}
		catch (Exception ex)
		{
			Warn("「僵尸显示加成」切换异常（已吞）：" + ex.Message);
		}
	}

	// ---------------------------------------------------------------- v1.27.0 图鉴开关（UI）

	/// <summary>造「图鉴显示冷却」勾选框（v1.27.0）。样式与其它开关一致。</summary>
	private CheckBox MakeAlmanacCdCheckBox()
	{
		CheckBox cb = new CheckBox();
		cb.Name = AlmanacCdCheckBoxName;
		cb.Text = "图鉴显示冷却";
		cb.Alignment = HorizontalAlignment.Center;
		cb.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
		cb.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		cb.AddThemeConstantOverride("outline_size", 5);
		cb.AddThemeFontSizeOverride("font_size", 14);
		cb.ButtonPressed = _showAlmanacCd;
		cb.Connect("toggled", Callable.From(new Action<bool>(OnAlmanacCdChanged)));
		return cb;
	}

	/// <summary>「图鉴显示冷却」下面的说明小字。</summary>
	private Label MakeAlmanacCdSubLabel()
	{
		Label sub = new Label();
		sub.Name = AlmanacCdCheckBoxName + "Sub";
		sub.Text = "— 图鉴/详情面板显示「满CD」静态值，不是战斗中剩余 —";
		sub.HorizontalAlignment = HorizontalAlignment.Center;
		sub.MouseFilter = Control.MouseFilterEnum.Ignore;
		sub.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 1));
		sub.AddThemeConstantOverride("outline_size", 4);
		sub.AddThemeFontSizeOverride("font_size", 11);
		sub.AddThemeColorOverride("font_color", new Color(0.85f, 0.85f, 0.85f, 1f));
		sub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		sub.CustomMinimumSize = new Vector2(230f, 0f);
		return sub;
	}

	/// <summary>把「图鉴显示冷却」勾选框 + 说明追加到指定列（两个建面板路径都调，幂等）。</summary>
	private void AppendAlmanacCdControls(VBoxContainer target)
	{
		try
		{
			if (target == null || !GodotObject.IsInstanceValid(target)) { return; }
			if (target.FindChild(AlmanacCdCheckBoxName, false, false) != null) { return; }
			target.AddChild(MakeAlmanacCdCheckBox());
			try { target.AddChild(MakeAlmanacCdSubLabel()); } catch { }
		}
		catch (Exception ex)
		{
			Warn("追加「图鉴显示冷却」控件异常（已吞）：" + ex.Message);
		}
	}

	/// <summary>「图鉴显示冷却」切换：三处同步 + 立即刷新图鉴叠加行。</summary>
	private void OnAlmanacCdChanged(bool on)
	{
		try
		{
			_showAlmanacCd = on;
			PersistSwitch(HostKeyAlmanacCd, on);
			Info("开关[图鉴显示冷却] → " + (on ? "开" : "关")
				+ "；已落盘 " + HostKeyAlmanacCd + "=" + (on ? "true" : "false")
				+ "（cfg 键 " + AlmanacCdCfgKey + " 同步写入）");
			TickAlmanacCd();   // 立即生效，不等下一次 30 帧节流
		}
		catch (Exception ex)
		{
			Warn("「图鉴显示冷却」切换异常（已吞）：" + ex.Message);
		}
	}

	/// <summary>
	/// 「显示僵尸冷却」切换：**内存 → 宿主配置 → user:// cfg** 三处同步（与 9 类开关同一套路，
	/// 见 <see cref="PersistSwitch"/>），并打一条开关日志（受 enableLog 控制）。
	/// ⚠️ 宿主键名必须与 mod.json 的 settings.key 逐字一致（showZombieCd），否则 TrySave 整批拒绝。
	/// </summary>
	private void OnZombieCdChanged(bool on)
	{
		try
		{
			_showZombieCd = on;
			PersistSwitch(HostKeyZombieCd, on);
			Info("开关[显示僵尸冷却] → " + (on ? "开" : "关")
				+ "；已落盘 " + HostKeyZombieCd + "=" + (on ? "true" : "false")
				+ "（cfg 键 " + ZombieCdCfgKey + " 同步写入）");
		}
		catch (Exception ex)
		{
			Warn("「显示僵尸冷却」切换异常（已吞）：" + ex.Message);
		}
	}

	/// <summary>「只显示 ≥5 秒」开关切换（v1.19.0）。</summary>
	private void OnOnlyLongChanged(bool on)
	{
		try
		{
			_onlyLongTimers = on;
			// ★ v1.24.0：同时写宿主配置（键 only_long_timers）
			PersistSwitch(HostKeyOnlyLong, on);
			Info("开关[只显示 ≥5 秒] → " + (on ? ("开（总时长低于 " + ShortTimerThresholdSeconds.ToString("0.#") + " 秒的计时器整行不显示）") : "关"));
		}
		catch (Exception ex)
		{
			Warn("「只显示 ≥5 秒」切换异常（已吞）：" + ex.Message);
		}
	}

	private void OnFeatureToggleChanged(int idx, bool on)	{
		try
		{
			SetFeatureValue(idx, on);
			// ★ v1.24.0：9 类功能开关同时写宿主配置（键 showLoad / showObstacle / … 见 FeatureHostKeys）
			if (idx >= 0 && idx < FeatureHostKeys.Length) { PersistSwitch(FeatureHostKeys[idx], on); }
			else { SaveEnabled(); }
			Info("功能开关[" + FeatureText(idx) + "] → " + (on ? "开" : "关"));
		}
		catch (Exception ex)
		{
			Warn("功能开关切换异常（已吞）：" + ex.Message);
		}
	}

	/// <summary>
	/// 追加一行**非计时**信息（计数 / 状态 / 百分比…）。
	/// `Total = 0` ⇒ **永不参与**「只显示 ≥5 秒」过滤。
	/// </summary>
	private static void AddLine(
		System.Collections.Generic.List<(string Text, Color Color, double Total)> ls,
		string text, Color color)
	{
		ls.Add((text, color, 0.0));
	}

	/// <summary>
	/// 追加一行**计时**信息。`total` = 该计时器的**总时长**（秒）。
	///
	/// 「只显示 ≥5 秒」开关打开时，`total &lt; 4.9` 的行**整行不显示**
	/// （不是"剩到 4.9 才隐藏"，而是从头到尾都不出现）；
	/// 总时长 ≥ 4.9 的行则从满值一路显示到 0。
	/// 取不到总时长时传 0 ⇒ 该行不参与过滤（宁可显示，也不误藏）。
	/// </summary>
	private static void AddTimer(
		System.Collections.Generic.List<(string Text, Color Color, double Total)> ls,
		string text, Color color, double total)
	{
		ls.Add((text, color, total));
	}

	/// <summary>
	/// 加农炮装填的**总时长** = `CannonComponent.restTime`（public 字段，装填冷却配置值）。
	/// 取不到返回 0 ⇒ 该行不参与「总时长」过滤。
	/// </summary>
	private static double CannonRestTotal(object cannon)
	{
		try
		{
			if (cannon == null)
			{
				return 0.0;
			}
			FieldInfo f = typeof(CannonComponent).GetField("restTime",
				BindingFlags.Public | BindingFlags.Instance);
			if (f != null)
			{
				object v = f.GetValue(cannon);
				if (v != null)
				{
					return Convert.ToDouble(v);
				}
			}
		}
		catch { }
		return 0.0;
	}

	/// <summary>
	/// 土豆雷「准备」的**总时长** = `PotatoComponent.readyTime`（public float，默认 15s）。
	/// 取不到返回 0 ⇒ 不参与过滤。
	/// </summary>
	private static double PotatoReadyTotal(object potato)
	{
		try
		{
			if (potato == null)
			{
				return 0.0;
			}
			FieldInfo f = typeof(PotatoComponent).GetField("readyTime",
				BindingFlags.Public | BindingFlags.Instance);
			if (f != null)
			{
				object v = f.GetValue(potato);
				if (v != null)
				{
					return Convert.ToDouble(v);
				}
			}
		}
		catch { }
		return 0.0;
	}

	private bool CatOn(int cat)
	{
		switch (cat)
		{
			case 0: return _showLoad;        // 装填与核能
			case 1: return _showObstacle;    // 障碍物消失
			case 2: return _showObstacleHp;  // 障碍物血量
			case 3: return _showSpawn;       // 生成计时
			case 4: return _showOtherTimer;  // 角色计时器其他CD
			case 5: return _showGrowth;      // 成长与充能
			case 6: return _showProduce;     // 产出倒计时
			case 7: return _showCombat;      // 战斗辅助
			// ★ v1.26.0：9 = 「显示僵尸冷却」——**僵尸专属附加行**通道（ZombieCdA/B.cs），
			//   不参与 0..8 的 FeatureKeys/FeatureHostKeys 循环，只在这里开放一个语义化入口，
			//   让僵尸分支可以写成 `if (!CatOn(9)) return;`（防御性写法，实际外层已判过）。
			case 9: return _showZombieCd;
			default: return _showLevel;      // 等级与加速
		}
	}

	private bool GetFeatureValue(int idx)
	{
		switch (idx)
		{
			case 0: return _showLoad;
			case 1: return _showObstacle;
			case 2: return _showObstacleHp;
			case 3: return _showSpawn;
			case 4: return _showOtherTimer;
			case 5: return _showGrowth;
			case 6: return _showProduce;
			case 7: return _showCombat;
			default: return _showLevel;
		}
	}

	private void SetFeatureValue(int idx, bool v)
	{
		switch (idx)
		{
			case 0: _showLoad = v; break;
			case 1: _showObstacle = v; break;
			case 2: _showObstacleHp = v; break;
			case 3: _showSpawn = v; break;
			case 4: _showOtherTimer = v; break;
			case 5: _showGrowth = v; break;
			case 6: _showProduce = v; break;
			case 7: _showCombat = v; break;
			default: _showLevel = v; break;
		}
	}

	private static string FeatureText(int idx)
	{
		switch (idx)
		{
			case 0: return "装填与核能";
			case 1: return "障碍物消失";
			case 2: return "障碍物血量";
			case 3: return "生成计时";
			case 4: return "角色计时器其他CD";
			case 5: return "成长与充能";
			case 6: return "产出倒计时";
			case 7: return "战斗辅助";
			default: return "等级与加速";
		}
	}

	/// <summary>
	/// 读 **user://HealthCooldownLine.cfg**（**兜底路径**，v1.24.0 起不再是主持久层）。
	/// 调用点只有两个，且都以 <see cref="_hostSwitchesLoaded"/> == false 为前提：
	///   · Initialize（老宿主读不到宿主配置时）；
	///   · OnAllModsLoaded / OnRuntimeSettingsChangedImpl 的兜底分支。
	/// 顺序设计：**宿主配置 → cfg → 内置默认值**（方向不可反，反了就会出现用户报的
	/// 「战斗页改了、重进关卡又变回配置页的值」）。
	/// </summary>
	private void LoadEnabled()
	{
		try
		{
			ConfigFile cf = new ConfigFile();
			if (cf.Load(ConfigPath) == Error.Ok)
			{
				object v = cf.GetValue("mod", "cooldown_line_enabled", true);
				_enabled = (v is bool b) ? b : true;
				// ★ v1.19.0「只显示 ≥5 秒」（缺键默认 false = 不影响老用户观感）
				object lv = cf.GetValue("mod", OnlyLongKey, false);
				_onlyLongTimers = (lv is bool lb) ? lb : false;
				// 6 类功能开关（v1.9.0；缺键时默认开，兼容老配置）
				for (int i = 0; i < FeatureKeys.Length; i++)
				{
					object fv = cf.GetValue("mod", FeatureKeys[i], true);
					SetFeatureValue(i, (fv is bool fb) ? fb : true);
				}
				// ★ v1.26.0「显示僵尸冷却」（缺键默认开）
				object zv = cf.GetValue("mod", ZombieCdCfgKey, true);
				_showZombieCd = (zv is bool zb) ? zb : true;
				// ★ v1.28.0「僵尸显示加成」（缺键默认**关**）
				object bv2 = cf.GetValue("mod", ZombieBoostCfgKey, false);
				_showZombieBoost = (bv2 is bool bb2) ? bb2 : false;
				// ★ v1.27.0「图鉴显示冷却」（缺键默认开）
				object av = cf.GetValue("mod", AlmanacCdCfgKey, true);
				_showAlmanacCd = (av is bool ab) ? ab : true;
			}
		}
		catch (Exception ex)
		{
			if (!_configFaultReported)
			{
				_configFaultReported = true;
				Warn("读取开关配置失败（用默认值 开）：" + ex.Message);
			}
		}
	}

	/// <summary>
	/// 写 **user://HealthCooldownLine.cfg**（兜底/兼容旧用户，v1.24.0 起与宿主配置**同时**写）。
	/// ⚠️ cfg 的键名（feature_load / feature_obstacle / …）与宿主配置的键名（showLoad / showObstacle / …）
	///    **故意不同**：cfg 是老格式，别混用；宿主写入统一走 <see cref="TrySaveHostSwitch"/>。
	/// </summary>
	private void SaveEnabled()
	{
		try
		{
			ConfigFile cf = new ConfigFile();
			cf.SetValue("mod", "cooldown_line_enabled", _enabled);
			// ★ v1.19.0「只显示 ≥5 秒」
			cf.SetValue("mod", OnlyLongKey, _onlyLongTimers);
			// 6 类功能开关（v1.9.0）
			for (int i = 0; i < FeatureKeys.Length; i++)
			{
				cf.SetValue("mod", FeatureKeys[i], GetFeatureValue(i));
			}
			// ★ v1.26.0「显示僵尸冷却」
			cf.SetValue("mod", ZombieCdCfgKey, _showZombieCd);
			// ★ v1.28.0「僵尸显示加成」
			cf.SetValue("mod", ZombieBoostCfgKey, _showZombieBoost);
			// ★ v1.27.0「图鉴显示冷却」
			cf.SetValue("mod", AlmanacCdCfgKey, _showAlmanacCd);
			cf.Save(ConfigPath);
		}
		catch (Exception ex)
		{
			if (!_configFaultReported)
			{
				_configFaultReported = true;
				Warn("保存开关配置失败（本次游戏内仍生效，重启后回到上次保存值）：" + ex.Message);
			}
		}
	}

	// ============================================================ 战斗设置页 → 宿主配置（v1.24.0）
	//
	// 用户原话：「各个 mod 在战斗设置页中的设置，不会及时保存。重新进入关卡还是默认设置
	//            或者是配置页的设置。」
	//
	// 根因（宿主源码实锤，unpack/addons/ModEditor/ModSystem/）：
	//   · XWModSettings.TrySave → XWModSettingsService.Save：逐键 TryValue 校验，
	//     **任一键非法 ⇒ 整批不落盘**；落盘成功才 active.Apply(values, keys) → 触发 Changed；
	//   · 本 Mod 此前**从未调用过 TrySave**：11 个开关只写 user://HealthCooldownLine.cfg，
	//     而 RefreshSwitches() 又用宿主配置覆盖内存 ⇒ 战斗页的改动下次必被还原成
	//     「配置页的值 / 默认值」——正是用户看到的现象。
	//
	// 现在的规则：控件回调 = ①宿主配置（键名与 mod.json 逐字一致，值类型必须是 bool）
	//                       ②cfg（只为兼容旧版本，**不再压过宿主配置**）。

	/// <summary>
	/// 宿主「Mod 配置」页是否正开着（本 Mod 那一页）。
	/// 判据：宿主给每个设置项都渲染一个 `Reset_&lt;设置键&gt;`（XWModToolsPanel.cs:4658），
	/// 这里用本 Mod 独占的键 `showLoad` 做锚点，既准确又便宜。
	/// ⚠️ 该页是「草稿 + 显式保存」机制且**不订阅** Settings.Changed（XWModToolsPanel 实测无订阅）
	///   ⇒ 页面开着时任何第三方 TrySave 都会让页面的下一次保存因指纹不符而整批失败。
	/// </summary>
	private bool HostConfigPageOpen()
	{
		try
		{
			Node root = (_tree != null && GodotObject.IsInstanceValid(_tree)) ? _tree.Root : null;
			if (root == null) { return false; }
			return root.FindChild("Reset_" + FeatureHostKeys[0], true, false) != null;
		}
		catch { return false; }
	}

	/// <summary>
	/// 把**一个**战斗页开关写进宿主配置（mod.json settings 里已声明的键）。
	/// 返回 true = 已落盘（宿主同时会 Apply ⇒ Settings.Changed ⇒ 本 Mod 重读，勾选框状态自洽）。
	///
	/// ⚠️ 值类型必须与声明一致：bool 键给 bool；给 string/int 会被 TryValue 拒绝 ⇒ **整批**都不落盘。
	/// ⚠️ 宿主 Save 有 `_saving` 重入锁：**绝不能在 Settings.Changed 回调里调用**（会被拒）。
	/// ⚠️ affectsGameplay=true 的键在联机/环境确认期间会被宿主拒绝；本 Mod 的显示开关全是 false。
	/// </summary>
	private bool TrySaveHostSwitch(string key, bool value)
	{
		XWModRuntimeContext ctx = _context;
		if (ctx == null || string.IsNullOrEmpty(key)) { return false; }
		try
		{
			System.Collections.Generic.Dictionary<string, object> changes
				= new System.Collections.Generic.Dictionary<string, object>(1);
			changes[key] = value;
			if (ctx.Settings.TrySave(changes, out XWModSettingsSaveResult result))
			{
				_hostSwitchesLoaded = true;
				return true;
			}
			Warn("宿主配置保存失败（" + key + "=" + (value ? "true" : "false") + "）："
				+ (result == null ? "无消息" : result.Message));
		}
		catch (Exception ex)
		{
			Warn("宿主配置保存异常（" + key + "，已吞）：" + ex.Message);
		}
		return false;
	}

	/// <summary>
	/// 战斗设置页任一开关变化的**统一落盘入口**：先写宿主配置（真正的持久层），
	/// 再写一遍 cfg（兜底/兼容旧用户）。两个都失败也只是"本次会话内生效"，绝不抛。
	/// </summary>
	private void PersistSwitch(string hostKey, bool value)
	{
		TrySaveHostSwitch(hostKey, value);
		SaveEnabled();
	}

	/// <summary>角色名的安全读取（诊断日志用）。</summary>
	private string SafeCharName(TowerDefenseCharacter character)
	{
		try
		{
			TowerDefenseCharacterConfig c = character.config;
			return (c != null && !string.IsNullOrEmpty(c.name)) ? c.name : character.Name.ToString();
		}
		catch { return character != null ? character.Name.ToString() : "<null>"; }
	}

	/// <summary>
	/// 蓄能咖啡豆的角色级特征字段（沿类型链找，按类型缓存）：
	/// level（当前等级）/ _produceInterval（充能间隔）/ _produceComponent / MaxLevel。
	/// 三件套齐全才认定是"蓄能类"角色，避免误伤其他带 level 字段的类。
	/// </summary>
	private void GetChargeFields(Type t,
		out FieldInfo fLevel, out FieldInfo fInterval, out FieldInfo fProdComp, out FieldInfo fMaxLevel)
	{
		FieldInfo[] arr;
		if (_chargeFieldCache.TryGetValue(t, out arr))
		{
			fLevel = arr[0]; fInterval = arr[1]; fProdComp = arr[2]; fMaxLevel = arr[3];
			return;
		}
		fLevel = FindFieldAlong(t, "level");
		fInterval = FindFieldAlong(t, "_produceInterval");
		fProdComp = FindFieldAlong(t, "_produceComponent");
		fMaxLevel = FindFieldAlong(t, "MaxLevel");
		_chargeFieldCache[t] = new FieldInfo[] { fLevel, fInterval, fProdComp, fMaxLevel };
	}

	/// <summary>
	/// 核弹磁力菇（MagnetShroomDM）的角色级字段（沿类型链找，按类型缓存）：
	/// ironCount（已收集铁器，属性 backing field）/ ironPerFullCharge（充满所需）/ _isArmed（可发射）。
	/// </summary>
	private void GetArmFields(Type t,
		out FieldInfo fIron, out FieldInfo fIronMax, out FieldInfo fArmed)
	{
		FieldInfo[] arr;
		if (_armFieldCache.TryGetValue(t, out arr))
		{
			fIron = arr[0]; fIronMax = arr[1]; fArmed = arr[2];
			return;
		}
		fIron = FindFieldAlong(t, "<ironCount>k__BackingField");
		if (fIron == null)
		{
			fIron = FindFieldAlong(t, "ironCount");
		}
		fIronMax = FindFieldAlong(t, "ironPerFullCharge");
		fArmed = FindFieldAlong(t, "_isArmed");
		_armFieldCache[t] = new FieldInfo[] { fIron, fIronMax, fArmed };
	}

	/// <summary>
	/// 是不是**磁力花盆**（`TowerDefensePlantMagnetPot`，杂交乐园）。
	/// 双通道判据：① 角色类名含 `MagnetPot`（mdprobe 实查：全库只此一个类）；
	///            ② config.name == "PlantMagnetPot"（解包实读，全库只此一处）。
	/// 任一路命中即可 —— 这样即使将来重命名/换脚本也能兜住。
	/// </summary>
	private static bool IsMagnetPot(TowerDefenseCharacter character, string charName)
	{
		try
		{
			if (character != null && character.GetType().Name.IndexOf("MagnetPot", StringComparison.Ordinal) >= 0)
			{
				return true;
			}
		}
		catch { }
		return charName != null && charName.IndexOf("MagnetPot", StringComparison.Ordinal) >= 0;
	}

	/// <summary>
	/// **磁力花盆的消化字段**（`TowerDefensePlantMagnetPot` 的角色级字段，沿类型链找，按类型缓存）：
	/// `_digesting`（bool，是否正在消化）/ `_digestTimer`（double，剩余秒数）。
	///
	/// ⚠️ 为什么不是组件：该植物的 ComponentSet 只有 `SlotComponent` + `CharacterTimerComponent`
	///   （`Scan` 0.2s 轮询），**没有 MagnetComponent** ⇒ ②.8 那条 `GetRuntime&lt;MagnetComponent&gt;`
	///   通道结构上就取不到它，这正是"磁力花盆不显示消化时间"的根因。
	/// ⚠️ 两个字段都是 `private`，必须带 NonPublic；`FindFieldAlong` 已含 Static 位（第六类坑）。
	/// </summary>
	private void GetDigestFields(Type t,
		out FieldInfo fDigesting, out FieldInfo fDigestTimer)
	{
		FieldInfo[] arr;
		if (_digestFieldCache.TryGetValue(t, out arr))
		{
			fDigesting = arr[0]; fDigestTimer = arr[1];
			return;
		}
		fDigesting = FindFieldAlong(t, "_digesting");
		fDigestTimer = FindFieldAlong(t, "_digestTimer");
		// 第三格顺手缓存 `DigestTime` 常量字段（每帧别重复走类型链找）
		FieldInfo fConst = FindFieldAlong(t, "DigestTime");
		_digestFieldCache[t] = new FieldInfo[] { fDigesting, fDigestTimer, fConst };
	}

	/// <summary>
	/// 磁力花盆的消化**总时长**：读类上的 `public const double DigestTime`（= 20.0）。
	/// `const` 是编译期字面量 ⇒ 必须走 `GetRawConstantValue()` 才是稳定通道
	/// （虽然实测 `GetValue` 对 `const double` 也返回值，但不依赖该行为）。
	/// 例外：`StartDigest()` 里实际是硬写 `_digestTimer = 20.0`，并未读该常量；
	/// 若将来两者分叉，以**常量**为准（它是官方声明的"消化时长"语义值）。
	/// </summary>
	private double ReadDigestConst(Type t)
	{
		try
		{
			FieldInfo[] arr;
			FieldInfo fi;
			if (_digestFieldCache.TryGetValue(t, out arr) && arr.Length >= 3)
			{
				fi = arr[2];
			}
			else
			{
				fi = FindFieldAlong(t, "DigestTime");
			}
			if (fi != null && fi.IsLiteral)
			{
				object raw = fi.GetRawConstantValue();
				if (raw != null) { return Convert.ToDouble(raw); }
			}
		}
		catch { }
		return 0.0;
	}

	/// <summary>
	/// **可累积弹数型角色**的字段（`TowerDefensePlantCabbagepultInside`，按类型缓存）：
	/// `fireNum`（属性，当前齐射发数）/ `maxFireNum`（public int 字段，上限）。
	///
	/// ⚠️ `fireNum` 在元数据里是**属性**（`get_fireNum`/`set_fireNum`），它的私有备份字段
	///   实测叫 **`_fireNum`**（不是编译器生成风格的 `<fireNum>k__BackingField`）——
	///   手写 `public int fireNum { get => _fireNum; set => _fireNum = value; }` 的结果。
	///   ⇒ 查找顺序：`<fireNum>k__BackingField` → `_fireNum` → `fireNum`（字段名兜底）。
	///   `maxFireNum` 是普通 public 字段，直接读。
	/// </summary>
	private void GetAccumFireFields(Type t,
		out FieldInfo fFireNum, out FieldInfo fMaxFireNum)
	{
		FieldInfo[] arr;
		if (_accumFireFieldCache.TryGetValue(t, out arr))
		{
			fFireNum = arr[0]; fMaxFireNum = arr[1];
			return;
		}
		// ★ 实测（mdprobe 读 PlantsVsZombies.dll 元数据）：该类**没有**
		//   `<fireNum>k__BackingField`，手写备份字段叫 **`_fireNum`**
		//   （字段表：`maxFireNum : Int32` / `_fireNum : Int32` / 属性 `fireNum` + get_/set_）。
		//   ⇒ 依次尝试三条命名，全部带 NonPublic（`_fireNum` 是 private）。
		fFireNum = FindFieldAlong(t, "<fireNum>k__BackingField");
		if (fFireNum == null)
		{
			fFireNum = FindFieldAlong(t, "_fireNum");
		}
		if (fFireNum == null)
		{
			fFireNum = FindFieldAlong(t, "fireNum");
		}
		fMaxFireNum = FindFieldAlong(t, "maxFireNum");
		_accumFireFieldCache[t] = new FieldInfo[] { fFireNum, fMaxFireNum };
	}

	/// <summary>
	/// 读一个 int 值（字段：普通 / static / const 字面量都兼容），取不到返回 fallback。
	/// 用 `int.MinValue` 当"读失败"哨兵，再转成调用方给的 fallback ——
	/// 这样"真的读到 0"与"没读到"不会混淆（等级/弹数都可能是 0）。
	/// </summary>
	private static int ReadIntField(FieldInfo fi, object instance, int fallback)
	{
		if (fi == null)
		{
			return fallback;
		}
		int v = ReadConstOrFieldInt(fi, instance, int.MinValue);
		if (v != int.MinValue)
		{
			return v;
		}
		return fallback;
	}


	/// ★ 定案（17:32 日志 + GodotSharp 元数据实锤，2026-09-26）：
	///   **`Godot.Collections.Array&lt;T&gt;` 的基类是 Object ——与 `Godot.Collections.Array`
	///   没有继承关系**！所以 `as Godot.Collections.Array` 恒 null
	///   （v1.7.1~v1.7.4 一路失败的原因）。正确通道：**泛型 as（类型精确匹配）→
	///   IList&lt;float&gt; → 非泛型 IEnumerable（逐元素转换）**。
	/// </summary>
	private static bool TryReadFloatArray(object obj, out System.Collections.Generic.List<double> values)
	{
		values = null;
		try
		{
			if (obj == null)
			{
				return false;
			}
			Godot.Collections.Array<float> gF = obj as Godot.Collections.Array<float>;
			if (gF != null && gF.Count > 0)
			{
				values = new System.Collections.Generic.List<double>(gF.Count);
				for (int i = 0; i < gF.Count; i++)
				{
					values.Add((float)gF[i]);
				}
				return true;
			}
			System.Collections.Generic.IList<float> lF
				= obj as System.Collections.Generic.IList<float>;
			if (lF != null && lF.Count > 0)
			{
				values = new System.Collections.Generic.List<double>(lF.Count);
				for (int i = 0; i < lF.Count; i++)
				{
					values.Add(lF[i]);
				}
				return true;
			}
			System.Collections.IEnumerable seq = obj as System.Collections.IEnumerable;
			if (seq != null)
			{
				values = new System.Collections.Generic.List<double>();
				foreach (object o in seq)
				{
					if (o is float f)
					{
						values.Add(f);
					}
					else if (o is double d)
					{
						values.Add(d);
					}
					else if (o is Godot.Variant v)
					{
						values.Add((float)v);
					}
					else if (o != null)
					{
						values.Add(Convert.ToDouble(o));
					}
				}
				if (values.Count > 0)
				{
					return true;
				}
			}
		}
		catch { }
		values = null;
		return false;
	}

	/// <summary>
	/// 读 Godot 数组的**元素个数**，必须兼容 `Godot.Collections.Array&lt;T&gt;`。
	///
	/// ⚠️⚠️ 本项目的**反复踩过的坑**（v1.7.1~v1.7.4 与 v1.19.3 两次因此失败，2026-09-26 定案）：
	///   `Godot.Collections.Array&lt;T&gt;` 的基类是 **Object**，
	///   与 `Godot.Collections.Array` **没有任何继承关系**
	///   ⇒ `o is Godot.Collections.Array` **恒为 false**、`as` **恒为 null**，
	///     而且**不报错**（所以极难发现：表现只是"数值一直是 0"）。
	///
	/// 正确通道（按可靠性排序，本函数依次尝试）：
	///   ① 非泛型 `Godot.Collections.Array`（游戏里也有这种字段）；
	///   ② **反射读 `Count` 属性** —— `Array&lt;T&gt;` 与 `Array` 都有，
	///      且**不需要知道 T**（这是"泛型精确匹配"之外最省事的通用办法）；
	///   ③ 非泛型 `ICollection.Count`；
	///   ④ 兜底：非泛型 `IEnumerable` 逐元素数。
	/// </summary>
	private static int GodotArrayCount(object obj)
	{
		try
		{
			if (obj == null)
			{
				return 0;
			}
			Godot.Collections.Array ga = obj as Godot.Collections.Array;
			if (ga != null)
			{
				return ga.Count;
			}
			PropertyInfo pc = obj.GetType().GetProperty("Count",
				BindingFlags.Public | BindingFlags.Instance);
			if (pc != null)
			{
				object v = pc.GetValue(obj);
				if (v is int n)
				{
					return n;
				}
			}
			System.Collections.ICollection col = obj as System.Collections.ICollection;
			if (col != null)
			{
				return col.Count;
			}
			System.Collections.IEnumerable seq = obj as System.Collections.IEnumerable;
			if (seq != null)
			{
				int c = 0;
				foreach (object unused in seq)
				{
					c++;
				}
				return c;
			}
		}
		catch { }
		return 0;
	}

	/// <summary>
	/// 读 Godot 的 **double** 数组（`Array&lt;double&gt;` / IList&lt;double&gt; / 非泛型枚举）。
	/// 与 <see cref="TryReadFloatArray"/> 同一套兼容策略 ——
	/// 关键是**泛型 `as` 精确匹配**，`Array&lt;T&gt;` 不能走非泛型 `Array` 通道。
	/// </summary>
	private static bool TryReadDoubleArray(object obj, out System.Collections.Generic.List<double> values)
	{
		values = null;
		try
		{
			if (obj == null)
			{
				return false;
			}
			Godot.Collections.Array<double> gD = obj as Godot.Collections.Array<double>;
			if (gD != null && gD.Count > 0)
			{
				values = new System.Collections.Generic.List<double>(gD.Count);
				for (int i = 0; i < gD.Count; i++)
				{
					values.Add(gD[i]);
				}
				return true;
			}
			System.Collections.Generic.IList<double> lD
				= obj as System.Collections.Generic.IList<double>;
			if (lD != null && lD.Count > 0)
			{
				values = new System.Collections.Generic.List<double>(lD.Count);
				for (int i = 0; i < lD.Count; i++)
				{
					values.Add(lD[i]);
				}
				return true;
			}
			System.Collections.IEnumerable seq = obj as System.Collections.IEnumerable;
			if (seq != null)
			{
				values = new System.Collections.Generic.List<double>();
				foreach (object o in seq)
				{
					if (o is double d)
					{
						values.Add(d);
					}
					else if (o is float f)
					{
						values.Add(f);
					}
					else if (o is Godot.Variant v)
					{
						values.Add(v.AsDouble());
					}
					else if (o != null)
					{
						values.Add(Convert.ToDouble(o));
					}
				}
				if (values.Count > 0)
				{
					return true;
				}
			}
		}
		catch { }
		values = null;
		return false;
	}

	/// <summary>
	/// 蓄能咖啡豆（EnergyBean）的角色级特征字段（沿类型链找，按类型缓存）：
	/// _chargeLevel / ChargeInterval / _produce / _chargeTimer。
	/// 三件套（等级+间隔+产出组件）齐全才认定，避免误伤其他类。
	/// </summary>
	private void GetEnergyBeanChargeFields(Type t,
		out FieldInfo fLevel, out FieldInfo fInterval, out FieldInfo fProduce, out FieldInfo fTimer)
	{
		FieldInfo[] arr;
		if (_chargeFieldCache2.TryGetValue(t, out arr))
		{
			fLevel = arr[0]; fInterval = arr[1]; fProduce = arr[2]; fTimer = arr[3];
			return;
		}
		fLevel = FindFieldAlong(t, "_chargeLevel");
		fInterval = FindFieldAlong(t, "ChargeInterval");
		fProduce = FindFieldAlong(t, "_produce");
		fTimer = FindFieldAlong(t, "_chargeTimer");
		_chargeFieldCache2[t] = new FieldInfo[] { fLevel, fInterval, fProduce, fTimer };
	}

	/// <summary>
	/// 沿类型链（含自身）按 DeclaredOnly 逐级找字段。
	/// ★★ 2026-09-26 第六类坑定案：必须带 <c>BindingFlags.Static</c>！
	///   EnergyBean 的 `ChargeInterval`/`MaxChargeLevel` 是**静态字段**（类级常量）——
	///   只带 Instance 时 GetField 返回 null（**不报错**），导致蓄能识别静默失败。
	///   （离线反射实测：_chargeLevel/_chargeTimer 找到、ChargeInterval/MaxChargeLevel 找不到，
	///   差异就在 static。static 字段的 GetValue 会忽略实例参数，直接传实例即可。）
	/// </summary>
	private static FieldInfo FindFieldAlong(Type t, string name)
	{
		const BindingFlags F = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
			| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		Type cur = t;
		while (cur != null)
		{
			FieldInfo fi = cur.GetField(name, F);
			if (fi != null)
			{
				return fi;
			}
			cur = cur.BaseType;
		}
		return null;

	}

	/// <summary>
	/// ★ v1.17.0：**等级型植物**（叠种升级）的字段（沿类型链找，按类型缓存）：
	/// `level`（当前等级，`public int level = 1`）/ `MaxLevel`（等级上限，`private const int`）。
	///
	/// 识别判据 = **该类型有 `public void LevelSet(int)` 方法**：
	///   · `TowerDefensePlantStressShroom`（增压大喷菇）→ `LevelSet(int)` ✅ 上限 4
	///   · `TowerDefensePlantPumpkinPea`（豆荚壳）    → `LevelSet(int)` ✅ 上限 3
	///   · `TowerDefensePlantSunShroomCharge`（充能阳光菇）→ **没有** `LevelSet` ❌
	///     它的 level 来自"按时间充能"，由 ②.10 分支显示 `充能N`，不能在这里重复。
	///
	/// ⚠️ 为什么不靠"有没有 level 字段"判定：蓄能咖啡豆/充能阳光菇都有 level，
	///   那样会误伤并把它们的显示吃掉（用户的"充能阳光显示等级"就是 ②.10 的成果）。
	/// ⚠️ `MaxLevel` 是 **const**（编译期字面量）⇒ `GetValue` 会抛
	///   `InvalidOperationException`，必须先用 `GetRawConstantValue()` 取；
	///   两者都包在 try 里，取不到就按 0 处理（显示成不带 `/上限` 的 `等级 N`）。
	/// </summary>
	private void GetLevelFields(Type t,
		out FieldInfo fLevel, out FieldInfo fMaxLevel)
	{
		FieldInfo[] arr;
		if (_lvFieldCache.TryGetValue(t, out arr))
		{
			fLevel = arr[0]; fMaxLevel = arr[1];
			return;
		}
		fLevel = null;
		fMaxLevel = null;
		try
		{
			// 只在"确属叠种升级型"时采信 level 字段
			bool hasLevelSet = false;
			const BindingFlags MF = BindingFlags.Instance | BindingFlags.Public
				| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
			for (Type cur = t; cur != null && !hasLevelSet; cur = cur.BaseType)
			{
				MethodInfo mi = cur.GetMethod("LevelSet", MF);
				if (mi != null && mi.GetParameters().Length == 1)
				{
					hasLevelSet = true;
				}
			}
			if (hasLevelSet)
			{
				fLevel = FindFieldAlong(t, "level");
				fMaxLevel = FindFieldAlong(t, "MaxLevel");
			}
		}
		catch
		{
			fLevel = null;
			fMaxLevel = null;
		}
		_lvFieldCache[t] = new FieldInfo[] { fLevel, fMaxLevel };
	}

	/// <summary>
	/// 读等级字段的整数值。`MaxLevel` 是 const（字面量）⇒ `FieldInfo.GetValue` 对
	/// 字面量字段会抛 `InvalidOperationException`，必须先走 `GetRawConstantValue()`。
	/// 取不到返回 fallback。
	/// </summary>
	private static int ReadConstOrFieldInt(FieldInfo fi, object instance, int fallback)
	{
		if (fi == null)
		{
			return fallback;
		}
		try
		{
			if (fi.IsLiteral)
			{
				object raw = fi.GetRawConstantValue();
				if (raw != null)
				{
					return Convert.ToInt32(raw);
				}
			}
		}
		catch { }
		try
		{
			object v = fi.GetValue((fi.IsStatic || fi.IsLiteral) ? null : instance);
			if (v != null)
			{
				return Convert.ToInt32(v);
			}
		}
		catch { }
		return fallback;
	}

	/// <summary>
	/// "加成类" buff 键白名单（v1.10.8）——这些 buff 的效果不一定落在我们监控的
	/// 发射/攻击字段上（如 TabooBean 的 timeScale 修改在更底层），此时直接把
	/// "身上挂着该加成"显示出来，保证用户能看到加成存在。
	/// （Coffee/MagicRootHaste 不列入——它们走"加速 +N%"通道。）
	/// </summary>
	private static readonly string[] BoostBuffKeys =
	{
		"TabooBean", "RedHeat", "Fluorescence", "Radiance",
		"ButterGene", "CornpultGene", "IceShroomGene",
	};

	private static bool IsBoostBuff(string key)
	{
		for (int i = 0; i < BoostBuffKeys.Length; i++)
		{
			if (BoostBuffKeys[i] == key)
			{
				return true;
			}
		}
		return false;
	}

	private static string BoostBuffName(string key)
	{
		switch (key)
		{
			case "TabooBean": return "毁灭";
			case "RedHeat": return "红热";
			case "Fluorescence": return "荧光";
			case "Radiance": return "光辉";
			default: return key;
		}
	}

	/// <summary>取角色类上的 damageScale 字段（按类型缓存；狂热星等"伤害加成"型植物有它）。</summary>
	private FieldInfo GetDmgField(Type t)
	{
		FieldInfo fi;
		if (_dmgFieldCache.TryGetValue(t, out fi))
		{
			return fi;
		}
		fi = FindFieldAlong(t, "damageScale");
		_dmgFieldCache[t] = fi;
		return fi;
	}

	/// <summary>取 buff 配置类上的 timeScaleValue 字段（按类型缓存；加速类 buff 都有它）。</summary>
	private FieldInfo GetBuffTimeScaleField(Type t)
	{
		FieldInfo fi;
		if (_buffTsCache.TryGetValue(t, out fi))
		{
			return fi;
		}
		fi = FindFieldAlong(t, "timeScaleValue");
		_buffTsCache[t] = fi;
		return fi;
	}

	/// <summary>
	/// 取该角色全部**运行时组件**（CharacterComponentRuntime：FireComponent / AttackComponent /
	/// CharacterTimerComponent / ProduceComponent / MagnetCoinComponent ...）。
	///
	/// ★ 0.34 → 0.35 关键修复：0.34 的私有字典 `ComponentManager._runtimeByInstanceId` 在 0.35 **被删除**
	///   （改为 `_resourceComponents` 列表 + `_appliedCreationPlan/_plannedInstances` + `_extraInstances` 索引）。
	///   旧实现只反射该字典 ⇒ 0.35 下 GetRuntimeDict 恒 null ⇒ FindComponentOfType/ComponentListHasType
	///   全部失效（Fire/Attack/MagnetCoin/Hurt/Bowling 等运行态通道静默消失）。
	///   0.35（以及 0.34，两个版本都有）提供**公开** `ComponentManager.ResourceComponents`
	///   （IReadOnlyList&lt;CharacterComponentRuntime&gt;，涵盖附加的全部资源组件与动态组件）；
	///   这里优先走公开 API；取不到时才依次回退旧 `_runtimeByInstanceId` 字典（0.34）
	///   与 0.35 的私有 `_resourceComponents` + `_extraInstances`（反射兜底）。
	/// </summary>
	private static System.Collections.Generic.List<CharacterComponentRuntime> GetRuntimeList(ComponentManager cm)
	{
		var list = new System.Collections.Generic.List<CharacterComponentRuntime>();
		if (cm == null)
		{
			return list;
		}
		// ① 公开 API（0.34/0.35 通用）：ResourceComponents（已过滤 Released）
		try
		{
			System.Collections.Generic.IReadOnlyList<CharacterComponentRuntime> rc = cm.ResourceComponents;
			if (rc != null)
			{
				for (int i = 0; i < rc.Count; i++)
				{
					CharacterComponentRuntime r = rc[i];
					if (r != null && !r.IsReleased)
					{
						list.Add(r);
					}
				}
				if (list.Count > 0)
				{
					return list;
				}
			}
		}
		catch { }
		// ② 0.34 回退：_runtimeByInstanceId 字典
		try
		{
			FieldInfo fi = typeof(ComponentManager).GetField("_runtimeByInstanceId",
				BindingFlags.Instance | BindingFlags.NonPublic);
			if (fi != null && fi.GetValue(cm) is System.Collections.IDictionary dic)
			{
				foreach (object v in dic.Values)
				{
					if (v is CharacterComponentRuntime r && !r.IsReleased && !list.Contains(r))
					{
						list.Add(r);
					}
				}
				if (list.Count > 0)
				{
					return list;
				}
			}
		}
		catch { }
		// ③ 0.35 反射兜底：_resourceComponents + _extraInstances
		try
		{
			FieldInfo frc = typeof(ComponentManager).GetField("_resourceComponents",
				BindingFlags.Instance | BindingFlags.NonPublic);
			if (frc != null && frc.GetValue(cm) is System.Collections.IEnumerable en)
			{
				foreach (object o in en)
				{
					if (o is CharacterComponentRuntime r && !r.IsReleased && !list.Contains(r))
					{
						list.Add(r);
					}
				}
			}
			FieldInfo fex = typeof(ComponentManager).GetField("_extraInstances",
				BindingFlags.Instance | BindingFlags.NonPublic);
			if (fex != null && fex.GetValue(cm) is System.Collections.IDictionary ex)
			{
				foreach (object v in ex.Values)
				{
					if (v is CharacterComponentRuntime r && !r.IsReleased && !list.Contains(r))
					{
						list.Add(r);
					}
				}
			}
		}
		catch { }
		return list;
	}

	/// <summary>
	/// 运行时组件注册表（InstanceId → CharacterComponentRuntime 的只读快照）。
	/// 0.35 兼容实现：由公开 `ResourceComponents` 构造；仅当公开 API 取不到时才回退私有字典。
	/// 保留 IDictionary 返回形态供旧调用点（FindComponentOfType / ComponentListHasType / 诊断）复用。
	/// </summary>
	private static System.Collections.IDictionary GetRuntimeDict(ComponentManager cm)
	{
		var map = new System.Collections.Generic.Dictionary<string, CharacterComponentRuntime>(
			StringComparer.Ordinal);
		foreach (CharacterComponentRuntime r in GetRuntimeList(cm))
		{
			string id = null;
			try { id = r.ComponentDefinition != null ? r.ComponentDefinition.InstanceId : null; }
			catch { }
			if (string.IsNullOrEmpty(id))
			{
				id = r.GetType().Name + "#" + map.Count;
			}
			if (!map.ContainsKey(id))
			{
				map[id] = r;
			}
		}
		return map.Count > 0 ? map : null;
	}

	/// <summary>
	/// 0.35 兼容：按 InstanceId 取运行时组件。优先调用公开 `ComponentManager.GetRuntime&lt;T&gt;(string)`
	/// （0.34/0.35 都有）；若返回 null/抛异常/已释放，再回退遍历公开 `ResourceComponents`：
	/// 逐个比对 ComponentDefinition.InstanceId（精确或 `前缀.` 后缀形式，如 character.attack.0）。
	/// 这样 0.35 内部索引（_plannedInstances/_extraInstances）若有差异也不会静默丢掉整条通道。
	/// </summary>
	private static T GetRuntimeSafe<T>(ComponentManager cm, string instanceId) where T : CharacterComponentRuntime
	{
		if (cm == null || string.IsNullOrEmpty(instanceId))
		{
			return null;
		}
		try
		{
			T hit = cm.GetRuntime<T>(instanceId);
			if (hit != null && !hit.IsReleased)
			{
				return hit;
			}
		}
		catch { }
		try
		{
			System.Collections.Generic.List<CharacterComponentRuntime> runtimes = GetRuntimeList(cm);
			for (int i = 0; i < runtimes.Count; i++)
			{
				CharacterComponentRuntime r = runtimes[i];
				if (r == null || !(r is T t) || t.IsReleased)
				{
					continue;
				}
				string id = null;
				try { id = r.ComponentDefinition != null ? r.ComponentDefinition.InstanceId : null; }
				catch { }
				if (string.IsNullOrEmpty(id))
				{
					continue;
				}
				if (string.Equals(id, instanceId, StringComparison.Ordinal)
					|| id.StartsWith(instanceId + ".", StringComparison.Ordinal))
				{
					return t;
				}
			}
		}
		catch { }
		return null;
	}

	/// <summary>
	/// 从运行时注册表里按类型找一个组件实例（不依赖 InstanceId——有些带后缀如 character.attack.0）。
	/// </summary>
	/// <summary>
	/// 「这株植物走的是血量产出（而非计时产出）」的统一判据。
	///
	/// **②.9 计时产出 与 ②.10 血量产出 必须严格互斥** —— 都用本方法判定，
	/// 一个取反、一个直用，就不可能同时显示（用户反馈"伪装向日葵又显示阳光生产时间
	/// 又显示次数"就是两者判据不一致造成的）。
	///
	/// 两个来源（任一为真即算）：
	///   ① **关卡**是我是僵尸系（IZM / IZM2）⇒ `ProduceComponent` 初始化时
	///      `isBaseIZM` 为真 ⇒ `_IZMMode = true` ⇒ 走 `ProcessHealthProduction`；
	///   ② **该组件自己的 `_IZMMode`**（定义里写死）⇒ 任何模式下都走血量产出。
	///      全库只有 `DisguiserSunFlowerProduceComponentDefinition.tres` 是这种，
	///      所以**伪装向日葵在普通关卡里也走血量产出**、没有计时器。
	/// </summary>
	private bool IsHealthProduceComponent(ProduceComponent pc)
	{
		if (pc == null)
		{
			return false;
		}
		try
		{
			return IsIzmLikeMode() || ReadProduceIzmFlag(pc);
		}
		catch { return false; }
	}

	/// <summary>
	/// 由血量产出的「已触发次数」。
	///
	/// ⚠️⚠️ 公式必须**减 1**（v1.19.2 修，用户反馈"显示的不是最大值，而是最大−1的值"）。
	///
	/// 推导（`ProduceComponent` / 伪装家族同款）：
	///     初始： hpNextInterval = 满血 / segments;
	///            hpNext         = 满血 − hpNextInterval;      ← 注意是"满血 − 一段"
	///     触发： while (hitpoints &lt;= hpNext) { hpNext -= 段长; Produce(); }
	///   ⇒ 满血时 `(满血 − hpNext) / 段长 = 1`，但**一次都还没触发** ⇒ 应减 1。
	///   ⇒ 第 k 次触发后 `hpNext = 满血 − (k+1)·段长` ⇒ `k = (满血 − hpNext)/段长 − 1`。
	///
	/// 例（segments=6）：满血 raw=1 → consumed=0 → 剩余 6/6；
	///   掉一段 raw=2 → consumed=1 → 剩余 5/6；…最后一次触发在血量归零时。
	/// </summary>
	private static int ConsumedSegments(double hpMax, float hpNext, float step, int segments)
	{
		if (step <= 0.0001f || segments <= 0)
		{
			return 0;
		}
		int raw = (int)Math.Floor((hpMax - hpNext) / step + 0.0001);
		int consumed = raw - 1;
		if (consumed < 0) { consumed = 0; }
		if (consumed > segments) { consumed = segments; }
		return consumed;
	}

	/// <summary>
	/// 读 `ProduceComponent._IZMMode`（走不走进度产出）。
	///
	/// 依据（`ProduceComponent.cs` 初始化）：
	///     isBaseIZM = instance.IsIZMMode() || instance.IsIZM2Mode();
	///     if (isBaseIZM) _IZMMode = true;
	///     _IZMMode = definition?._IZMMode ?? false;
	/// 全库只有 `DisguiserSunFlowerProduceComponentDefinition.tres` 把 `_IZMMode` 写成 `true`
	/// ⇒ **伪装向日葵在任何模式下都走血量产出**，判据必须带上它，
	///   否则它在第 8 章 / 杂交乐园 / 挑战等非 IZM 关卡里会漏显示。
	///
	/// 实例字段与定义字段任意一个为真即算真（实例优先，取不到再读定义）。
	/// </summary>
	private bool ReadProduceIzmFlag(ProduceComponent pc)
	{
		try
		{
			// ① 实例上的 _IZMMode（属性 <_IZMMode>k__BackingField，或同名字段）
			Type t = pc.GetType();
			PropertyInfo p = t.GetProperty("_IZMMode",
				BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
			if (p != null && p.GetValue(pc) is bool pb)
			{
				if (pb)
				{
					return true;
				}
			}
			FieldInfo f = t.GetField("_IZMMode",
				BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
			if (f != null && f.GetValue(pc) is bool fb && fb)
			{
				return true;
			}
			// ② 定义上的 _IZMMode
			PropertyInfo pd = t.GetProperty("ComponentDefinition",
				BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
			if (pd != null)
			{
				ProduceComponentDefinition def = pd.GetValue(pc) as ProduceComponentDefinition;
				if (def != null && def._IZMMode)
				{
					return true;
				}
			}
		}
		catch { }
		return false;
	}

	/// <summary>
	/// 当前是否处在「我是僵尸」系模式（IZM / IZM2）。
	///
	/// 依据：`TowerDefenseManager.IsIZMMode()` / `IsIZM2Mode()`（均为 public 实例方法），
	/// 实现上判的是 `currentLevelConfig.finishMethod ∈ {IZM, QUIZ, IZM2}`。
	/// 这正是 `ProduceComponent` 判断"走血量产出还是计时产出"用的同一套判据
	/// （`ProduceComponent.cs` L271：`instance.IsIZMMode() || instance.IsIZM2Mode()`），
	/// 所以**显示条件与游戏内部实际走哪条分支完全一致**，不会出现"显示了但其实是计时产出"。
	///
	/// ⚠️ 这里刻意**直接调用** `TowerDefenseManager` 的方法而不是反射：
	///   本工程 csproj 引用了游戏程序集（同文件的 `CannonComponent` 等也直接用），
	///   直接调用更清晰、也不会因反射签名写错而静默失效。
	/// </summary>
	private static bool IsIzmLikeMode()
	{
		try
		{
			TowerDefenseManager m = TowerDefenseManager.Instance;
			if (m == null)
			{
				return false;
			}
			return m.IsIZMMode() || m.IsIZM2Mode();
		}
		catch { return false; }
	}

	/// <summary>
	/// 把反射取到的"数值型装箱对象"转成 float。
	/// ⚠️ **不要用 `Convert.ToSingle(object)`** —— 游戏附带的 .NET 运行时是**裁剪过**的，
	///   项目已实测 `Convert.ToString(object)` 会抛 `Method not found`（血泪教训）。
	///   这里按类型显式分支，只走确定存在的 IL 指令。
	/// </summary>
	private static float ToFloat(object o)
	{
		if (o is float f) { return f; }
		if (o is double d) { return (float)d; }
		if (o is int i) { return i; }
		if (o is long l) { return l; }
		if (o is short s) { return s; }
		if (o is byte b) { return b; }
		return 0f;
	}

	/// <summary>
	/// 0.35 兼容：按名字读成员——**先属性、后字段**，沿继承链逐层找（Instance+Static / Public+NonPublic）。
	/// 0.35 把 TowerDefenseCharacterInstance.hitpoints、TowerDefenseCharacter.instance 等 public 字段改成了属性；
	/// 老代码用 GetField 会得到 null。本助手同时兼容字段（0.34 及 0.35 仍是字段的成员）与属性（0.35 改名成员）。
	/// 取不到/取值抛异常一律返回 false，调用方保留自己的兜底。
	/// </summary>
	private static bool TryGetMemberValue(object obj, string name, out object value)
	{
		value = null;
		if (obj == null || string.IsNullOrEmpty(name))
		{
			return false;
		}
		const BindingFlags F = BindingFlags.Instance | BindingFlags.Static
			| BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		Type t = obj.GetType();
		while (t != null && t != typeof(object))
		{
			try
			{
				PropertyInfo pi = t.GetProperty(name, F);
				if (pi != null && pi.CanRead && pi.GetIndexParameters().Length == 0)
				{
					MethodInfo getter = pi.GetGetMethod(true);
					value = pi.GetValue((getter != null && getter.IsStatic) ? null : obj);
					return true;
				}
			}
			catch { }
			try
			{
				FieldInfo fi = t.GetField(name, F);
				if (fi != null)
				{
					value = fi.GetValue(fi.IsStatic ? null : obj);
					return true;
				}
			}
			catch { }
			t = t.BaseType;
		}
		return false;
	}

	/// <summary>取成员值；找不到/异常返回 null。</summary>
	private static object GetMemberValue(object obj, string name)
	{
		object v;
		return TryGetMemberValue(obj, name, out v) ? v : null;
	}

	/// <summary>
	/// 读成员：优先用缓存的 FieldInfo（兼容 0.34 已实测仍为字段的成员）；缓存为空或取值为 null 时
	/// 回退 TryGetMemberValue（属性/字段双查，兼容 0.35 字段→属性变化）。
	/// </summary>
	private static object ReadMember(object obj, FieldInfo cached, string name)
	{
		if (cached != null)
		{
			try
			{
				object v = cached.GetValue(cached.IsStatic ? null : obj);
				if (v != null) { return v; }
			}
			catch { }
		}
		return GetMemberValue(obj, name);
	}

	private static T FindComponentOfType<T>(ComponentManager cm) where T : class	{
		try
		{
			// 0.35 修复：直接遍历公开 ResourceComponents（0.34 同 API），不再依赖被删除的
			//           ComponentManager._runtimeByInstanceId 私有字典。
			System.Collections.Generic.List<CharacterComponentRuntime> runtimes = GetRuntimeList(cm);
			for (int i = 0; i < runtimes.Count; i++)
			{
				if (runtimes[i] is T hit)
				{
					return hit;
				}
			}
		}
		catch { }
		return null;
	}

	/// <summary>
	/// 运行时注册表里是否存在指定类型名的组件（诊断用）。
	/// ★ 与 FindComponentOfType 同一根因修正：必须查 `_runtimeByInstanceId`
	/// （`componentList` 是 ComponentBase 体系，装的是另一批东西）。
	/// </summary>
	private bool ComponentListHasType(ComponentManager cm, string typeName)
	{
		try
		{
			if (string.IsNullOrEmpty(typeName))
			{
				return false;
			}
			// 0.35 修复：公开 ResourceComponents（涵盖全部运行时组件）+ 0.34 旧字段回退见 GetRuntimeList。
			System.Collections.Generic.List<CharacterComponentRuntime> runtimes = GetRuntimeList(cm);
			for (int i = 0; i < runtimes.Count; i++)
			{
				CharacterComponentRuntime v = runtimes[i];
				if (v != null && v.GetType().Name == typeName)
				{
					return true;
				}
			}
		}
		catch { }
		return false;
	}

	/// <summary>
	/// 诊断：把该角色「InstanceId → 组件」注册表的全部键列出来（取不到组件时定位用）。
	/// 注册表 = ComponentManager._runtimeByInstanceId（Dictionary&lt;string, CharacterComponentRuntime&gt;）。
	/// </summary>
	private string InstanceIdKeysDump(ComponentManager cm)
	{
		try
		{
			// 0.35：直接列公开 ResourceComponents 的 ComponentDefinition.InstanceId；兼容 0.34。
			System.Collections.Generic.List<CharacterComponentRuntime> runtimes = GetRuntimeList(cm);
			if (runtimes == null || runtimes.Count == 0)
			{
				return "?（运行时组件为空）";
			}
			var sb = new System.Text.StringBuilder();
			for (int i = 0; i < runtimes.Count; i++)
			{
				CharacterComponentRuntime r = runtimes[i];
				if (r == null) { continue; }
				string id = null;
				try { id = r.ComponentDefinition != null ? r.ComponentDefinition.InstanceId : null; }
				catch { }
				if (string.IsNullOrEmpty(id)) { id = r.GetType().Name; }
				if (sb.Length > 0) { sb.Append(','); }
				sb.Append(id);
			}
			return sb.Length > 0 ? sb.ToString() : "（空）";
		}
		catch { return "?"; }
	}

	/// <summary>计时器键名 → 中文前缀（键名来自各 *TimerComponentDefinition.tres 的命名）。</summary>
	private static string TimerLabel(string key)
	{
		switch (key)
		{
			case "Countdown": return "倒计时";
			case "Ready": return "准备";
			case "Spawn": return "生成";
			case "Destroy": return "销毁";
			case "AutoDestroy": return "消失";
			case "Armed": return "布雷";
			case "Open": return "张开";
			case "Close": return "闭合";
			case "Fire": return "开火";
			case "Power": return "蓄力";
			case "Put": return "放置";
			case "Regen": return "回复";
			case "Health": return "血量";
			case "Heal": return "治疗";
			// ★ v1.26.0（zombie-dev-b 申请 + Lead 2026-11-07 拍板）：僵尸侧的命名计时器键。
			//   B 批有 5 个僵尸（塞壬/守护术士/占卜术士/唤魔使/女巫）的 CD **全部**是
			//   `character.timer` 的命名计时器（InstanceId = "character.timer"），已被通用通道 ②
			//   显示 —— 以前显示成英文键名（`Cast 11.4s`）。补上映射后自动变中文，
			//   且**不会**产生第二行重复显示（这是它们的正解，不是"没做"）。
			//   证据：Siren 的 {Cast:12,Heal:1,Sing:5} / GuardMage·DivineMage·Evoker 的 {Cast} /
			//         Witch 的 {Throw}，见 研究-僵尸CD\B批-研究.md §16 与各自 *TimerComponentDefinition.tres。
			case "Cast": return "施法";
			case "Sing": return "歌唱";
			case "Throw": return "投掷";
			// ★ v1.26.0（zombie-dev-a 申请）：三叶草气球/三叶草多彩气球僵尸的 8 秒吹飞计时
			//   （TowerDefenseZombieBalloonBlover.cs:120 `_timer.Run("Clover", 8.0)`，同款 :137）
			//   走通用通道 ② 显示，原来露英文键名 `Clover 8.0s` ⇒ 补映射变中文。
			case "Clover": return "吹飞";
			// ★ v1.29.0（0.33新增僵尸「巨人号飞艇」）：它的空投计时器键名是 `Release`
			// （TowerDefenseZombieGargantuarAirship.cs:39 `_timer.Run("Release", GD.RandRange(7.0,10.0))`，
			// :178投完一轮再 Run；其 ComponentSet的 TimerDefinition也声明了 `{"Release":8.0}`）
			// ⇒走通用通道②显示，以前会露出英文键名 `Release7.4s`，补映射变中文。
			case "Release": return "空投";
			default: return key;
		}
	}

	/// <summary>
	/// 把一个角色的**全部组件**列进日志（诊断用）。
	/// 目的：确认加农炮角色身上到底挂了哪些组件、它们的 InstanceId 是什么，
	/// 从而判断 GetRuntime<CannonComponent>("character.cannon") 为什么取不到。
	/// ComponentManager.componentList 是组件数组；拿不到就退化成只报 componentDictionary 的键。
	/// </summary>
	private void DumpComponents(TowerDefenseCharacter character, string nm)
	{
		try
		{
			ComponentManager cm = character.componentManager;
			if (cm == null)
			{
				Info("组件清单[" + nm + "]：componentManager 为 null");
				return;
			}
			var sb = new System.Text.StringBuilder();
			sb.Append("组件清单[").Append(nm).Append("]：");
			// 1) componentList（数组，元素是组件实例）
			try
			{
				// 0.35 适配：ComponentManager.componentList 由 public 字段改为 internal（0.34→0.35 API 变化）。
				// 这里只是诊断输出，改用反射读取，避免编译期直接依赖其可见性。
				System.Collections.IEnumerable list = null;
				var _clField = typeof(ComponentManager).GetField("componentList",
					System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
				if (_clField != null && _clField.GetValue(cm) is System.Collections.IEnumerable _clList) { list = _clList; }
				int n = 0;
				if (list != null)
				{
					foreach (object o in list)
					{
						if (o == null) { continue; }
						sb.Append(" <").Append(o.GetType().Name).Append(">");
						n++;
					}
				}
				sb.Append("  [componentList 共 ").Append(n).Append("]");
			}
			catch (Exception e1) { sb.Append(" componentList 读取失败:").Append(e1.Message); }
			// 2) 直接试一把：能不能按类型拿到
			try
			{
				CannonComponent cc = GetRuntimeSafe<CannonComponent>(cm, CannonInstanceId);
				sb.Append("  GetRuntime(cannon)=").Append(cc == null ? "null" : cc.GetType().Name);
			}
			catch (Exception e2) { sb.Append(" GetRuntime(cannon) 抛:").Append(e2.Message); }
			Info(sb.ToString());
		}
		catch (Exception ex)
		{
			Info("组件清单[" + nm + "] 输出失败：" + ex.Message);
		}
	}

	/// <summary>
	/// 装填剩余时间。
	/// <c>_restTimerRemaining</c> 本身就是「还剩几秒」（不是"已过时间"），直接用；
	/// <c>_restTimerRunning</c> 为假表示没在装填 ⇒ 不显示这一行。
	/// </summary>
	private bool TryGetRemaining(CannonComponent cannon, out double remaining)
	{
		remaining = 0;
		if (!EnsureReflection())
		{
			return false;
		}
		object runningObj = _fRunning.GetValue(cannon);
		if (runningObj is bool running && !running)
		{
			return false;
		}
		object remObj = _fWait.GetValue(cannon);
		if (remObj == null)
		{
			return false;
		}
		double rem = Convert.ToDouble(remObj);
		if (rem <= 0)
		{
			return false;   // 装填完毕
		}
		remaining = rem;
		return true;
	}

	/// <summary>
	/// 反射缓存。拿不到就永久放弃（只报一次），而不是每帧重试。
	/// 注意类型名里带命名空间差异的可能：先按全名找，找不到再退回遍历。
	/// </summary>
	private bool EnsureReflection()
	{
		if (_reflectionReady)
		{
			return true;
		}
		if (_reflectionFailed)
		{
			return false;
		}
		try
		{
			Type cannonType = typeof(CannonComponent);
			// 这些在 CannonComponent 里是 private 字段 ⇒ 必须带 NonPublic；
			// 一并带 Static（第六类坑教训：静态配置字段用 Instance-only 查找会恒 null 且不报错）
			const BindingFlags F = BindingFlags.Instance | BindingFlags.Static
				| BindingFlags.Public | BindingFlags.NonPublic;
			_fRunning = cannonType.GetField("_restTimerRunning", F);
			_fWait = cannonType.GetField("_restTimerRemaining", F);
			_fCurrent = cannonType.GetField("restTime", F);
			// 土豆雷 / 篮球 / 投石车 / 命名计时器（private 字段要带 NonPublic）
			Type potatoType = typeof(PotatoComponent);
			_fPotatoRun = potatoType.GetField("_readyTimerRunning", F);
			_fPotatoRemain = potatoType.GetField("_readyTimerRemaining", F);
			Type bowlType = typeof(BowlingComponent);
			_fBowlHit = bowlType.GetField("hitNum", F);
			_fBowlMax = bowlType.GetField("maxHitNum", F);
			Type catType = typeof(CatapultComponent);
			_fCatCur = catType.GetField("currentProjectileNum", F);
			_fCatMax = catType.GetField("projectileNum", F);
			Type timerType = typeof(CharacterTimerComponent);
			_fTimerRun = timerType.GetField("timerRunning", F);
			_fTimerWait = timerType.GetField("timerWaitTime", F);
			_fTimerCur = timerType.GetField("timerCurrent", F);
			// 大嘴花咀嚼（ChomperComponent）：isChew=true 时显示"咀嚼 X.Xs"
			Type chomperType = typeof(ChomperComponent);
			_fChompChew = chomperType.GetField("isChew", F);
			_fChompTime = chomperType.GetField("chewTime", F);
			_fChompCur = chomperType.GetField("currentChewTime", F);
			_fChompTimer = chomperType.GetField("chewTimer", F);
			// 长大（GrowUpComponent）：growUpTime 数组 + reach 索引 + timer 已过
			Type growType = typeof(GrowUpComponent);
			_fGrowTimer = growType.GetField("timer", F);
			_fGrowReach = growType.GetField("growUpReach", F);
			_fGrowTimes = growType.GetField("growUpTime", F);
			// 周期区域事件（PeriodicAreaEventComponent）：staticTime 周期 + timer 已过
			Type perType = typeof(PeriodicAreaEventComponent);
			_fPerStaticTime = perType.GetField("staticTime", F);
			_fPerTimer = perType.GetField("timer", F);
			// 磁力消化（MagnetComponent）：breakDownTime 总时长 + breakDownTimer 已过 + 目标护甲
			Type magType = typeof(MagnetComponent);
			_fMagBreakTotal = magType.GetField("breakDownTime", F);
			_fMagBreakTimer = magType.GetField("breakDownTimer", F);
			_fMagArmor = magType.GetField("_breakDownArmor", F);
			// 阳光产出（ProduceComponent）：timer 已过 + 有效间隔 + 产出类型
			Type prodType = typeof(ProduceComponent);
			_fProdTimer = prodType.GetField("timer", F);
			_fProdEffInterval = prodType.GetField("_effectiveProduceInterval", F);
			_fProdInterval = prodType.GetField("_produceInterval", F);
			_fProdType = prodType.GetField("<produceType>k__BackingField", F);
			// IZM 血量产出：hpNext 是**已消耗到的血量阈值游标**（单向递减），
			//   hpNextInterval 是每段血量（= 初始 hitpoints / healthProductionSegments）。
			//   两者都是 public 字段（ProduceComponent.cs L68/L70）。
			_fProdHpNext = prodType.GetField("hpNext", F);
			_fProdHpNextInterval = prodType.GetField("hpNextInterval", F);
			// 缠绕海草（TanglekelpComponent）：已抓 / 上限
			Type tkType = typeof(TanglekelpComponent);
			_fTkCur = tkType.GetField("currentGrabNum", F);
			_fTkMax = tkType.GetField("grabNum", F);
			// 墓碑破坏者（GravebusterComponent）：吞噬时长 + 运行中 + 开始时刻(ms)
			Type gbType = typeof(GravebusterComponent);
			_fGraveDur = gbType.GetField("consumeDuration", F);
			_fGraveRun = gbType.GetField("_consumeRunning", F);
			_fGraveStart = gbType.GetField("_consumeStartedAtMsec", F);
			// 攻击组件（AttackComponent）：攻击/生成间隔 + 计时（"生成僵尸"倒计时用）
			Type atkType = typeof(AttackComponent);
			_fAtkInterval = atkType.GetField("attackInterval", F);
			_fAtkTimer = atkType.GetField("timer", F);
			_fAtkIntervalBase = atkType.GetField("attackIntervalBase", F);
			// buff 容器（速度倍率用）：TowerDefenseCharacter.buff : BuffComponent
			_fBuffDict = typeof(BuffComponent).GetField("_buffDictionary", F);
			// 发射组件（FireComponent，射手/杨桃系）：加速倍率 + 间隔 + 多发
			Type fireType = typeof(FireComponent);
			_fFireTimeScale = fireType.GetField("timeScale", F);
			_fFireIntervalBase = fireType.GetField("fireIntervalBase", F);
			_fFireInterval = fireType.GetField("fireInterval", F);
			_fFireTimer = fireType.GetField("timer", F);
			_fFireNum = fireType.GetField("fireNum", F);
			_fFireCurNum = fireType.GetField("currentFireNum", F);
			// 动画精灵时间缩放（猫窝 cadence 探针用）
			_fSpriteTimeScale = typeof(AdobeAnimateSprite).GetField("_timeScale", F);
			// 障碍物血量文本（ShowHealthComponent 的本体血量显示文本）
			_fBodyText = typeof(ShowHealthComponent).GetField("_bodyDisplayText", F);
			// 障碍物血量状态（HealthLabelState 结构，含 Current/Maximum——真实数值来源）
			_fBodyState = typeof(ShowHealthComponent).GetField("_bodyLabelState", F);
			// 障碍物血量 Label（血条本体 Label 的 Text，游戏常显 "HP:x/y"）
			_fBodyLabel = typeof(ShowHealthComponent).GetField("bodyHitpointLabel", F);
			// 血量真身：HurtComponent 持有的角色实例（hitpoints / hitpointsBase）
			_fDamageInstance = typeof(HurtComponent).GetField("_damageInstance", F);
			if (_fRunning == null || _fWait == null)
			{
				_reflectionFailed = true;
				Warn("找不到预期字段（CannonComponent._restTimerRunning/_restTimerRemaining），"
					+ "本 Mod 不生效。缺：" + MissingList());
				return false;
			}
			_reflectionReady = true;
			return true;
		}
		catch (Exception ex)
		{
			_reflectionFailed = true;
			Warn("反射准备失败，本 Mod 不生效：" + ex.Message);
			return false;
		}
	}

	private string MissingList()
	{
		string s = "";
		if (_fRunning == null) { s += "_restTimerRunning "; }
		if (_fWait == null) { s += "_restTimerRemaining "; }
		return s.Length == 0 ? "(无)" : s.Trim();
	}

	// ---------------------------------------------------------------- 日志
	// 每条出错路径各用一个「已报告」标志，不共用（技能文档 §4）。

	private bool _initFaultReported;

	/// <summary>
	/// 诊断日志总开关（v1.14.1 用户要求：**注释 log 生成**）——false 时 `Info` 全部静默。
	/// 诊断代码与探针逻辑完整保留（只是跳过输出），改回 true 即恢复；`Warn`（异常报告）不受影响。
	/// </summary>
	private static bool EnableInfoLog;   // 由 Initialize 从「Mod 配置」读取（原为编译期常量）   // v1.16.3：验证完毕，关闭诊断日志

	private void Info(string msg)
	{
		if (!EnableInfoLog)
		{
			return;
		}
		try { if (_context != null) { _context.Log(LogPrefix + msg); } else { GD.Print(LogPrefix + msg); } }
		catch { }
	}

	private void Warn(string msg)
	{
		if (!EnableInfoLog) { return; }
		// ★ 2026-10-14：该输出原先绕过日志开关，现统一受 enableLog 控制
		try { if (_context != null) { _context.Warn(LogPrefix + msg); } else { GD.PrintErr(LogPrefix + msg); } }
		catch { }
	}
	private bool _settingsSubscribedHcl;

	private void OnRuntimeSettingsChanged(System.Collections.Generic.IReadOnlyList<string> keys)
	{
		try
		{
			// ★ 配置保存后重读（各 Mod 的应用逻辑保持既有入口）
			OnRuntimeSettingsChangedImpl(keys);
		}
		catch { }
	}


	private void OnRuntimeSettingsChangedImpl(System.Collections.Generic.IReadOnlyList<string> keys)
	{
		if (_context == null) { return; }
		// ★ v1.24.0：宿主配置变了 ⇒ 以宿主配置为准（这一步是"配置页改完立刻生效"的正路），
		//   读不到（老宿主）才退回 cfg。⚠️ 本回调由宿主 Apply 触发，此时宿主 _saving=true，
		//   **绝不能在这里 TrySave**（会被拒："不能在配置变化通知中再次保存配置"）。
		_hostSwitchesLoaded = RefreshSwitches(_context);
		if (!_hostSwitchesLoaded) { LoadEnabled(); }
		ReadModifyPanelSetting(_context);
		EnableInfoLog = false;   // ★ 2026-10-14 用户要求：默认关闭所有日志（原：EnableInfoLog = ReadLogSetting(_context)）
		Info("配置已重读。");
	}
}
