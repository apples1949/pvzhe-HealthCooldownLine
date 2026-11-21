// ============================================================================
//  ZombieCdC.cs —— 0.33.0 新增 7 只僵尸的专属 CD / 数值显示（partial class 的一部分）
//
//  所属：mods\HealthCooldownLine（「血条·装填倒计时」v1.29.0 起）
//  背景：游戏的 0.33.0.0 版本新增了 7 只僵尸（清单来源不是更新日志，而是
//        `Asset\Config\Character\CharacterResource.json` 与 0.32 的键集合差集：
//        ZombieGargantuarAirship / ZombieBalloonImp / ZombiePogoballSquash /
//        ZombieSeaDemonHP / ZombieCatapultFB / ZombieZamboniPolevaulter / ZombieJackGhost）。
//
//  ── 契约（与 A/B 批完全一致，见 研究-僵尸CD\00-框架与契约.md）───────────────
//   · 本文件与 `HealthCooldownLineEntry.cs` / `ZombieCdA.cs` / `ZombieCdB.cs` 是**同一个类**
//     ⇒ `AddLine` / `AddTimer` / `BusyColor` / `ReadyColor` / `DisabledColor` / `MaxTotalLines` /
//       `ZombieField` / `ZombieNum` / `ZombieFlag` / `ZombieCdDisplayable` /
//       `AClassIs` / `ACountUpFixed` **直接可用，绝不重复定义**（否则 CS0111 整包炸掉）。
//   · 实现点必须是 `partial void`，**不加**访问修饰符。
//   · 门控（僵尸类型 / 「显示僵尸冷却」开关 / 总开关 / 行数上限）已由
//     `TryCollectZombieCdLines` 判过；这里只负责"给数据"。
//   · 每一只僵尸单独 try/catch：一只读崩不影响后面的分支。
//
//  ── 本批逐只结论（证据与行号见 _work\reports\cdmod.md §1.2）───────────────
//   🆕 本文件新增分支（2 只）：
//     · 巨人号飞艇 ZombieGargantuarAirship —— `乘客 N`（剩余可空投的气球小鬼数，初始化 4）
//       ＋ 空投倒计时由**通用通道②**显示（TimerLabel 新增 `Release → 空投`）。
//     · 幽灵玩偶匣僵尸 ZombieJackGhost —— `自爆 X.Xs`（bombTime 9~20 秒随机）
//       ＋ 魅惑态下的 `脱离 X.Xs`（timer/time = 40 秒，正常对局不推进 ⇒ 不显示）。
//   ♻ 既有通道已覆盖（不在本文件重复写，原因见各段注释）：
//     · 魅惑海妖僵尸 ZombieSeaDemonHP —— A 批"海妖僵尸"分支按 `charName.StartsWith("ZombieSeaDemon")`
//       命中（`ZombieCdA.cs` 的 `AClassIs`），它自己的 `timer`/`spawnNext` 字段与海妖僵尸同名同义
//       （15 秒召唤一批魅惑海草潜水僵尸）⇒ 战斗内与图鉴静态都已有显示。
//     · 支援橄榄投石车僵尸 ZombieCatapultFB —— 通用通道⑤「投石车剩弹」按
//       `character.catapult`（InstanceId）读 `currentProjectileNum/projectileNum` ⇒ 已有 `剩弹 20/20`。
//   ❌ 判为"不可显示"（3 只，理由写在 _work\reports\cdmod.md §1.2，不硬凑）：
//     · 气球小鬼僵尸 ZombieBalloonImp：无任何计时字段（只有 speed/pop/emerging 与护具血量，
//       护具血量由游戏原生血条显示）。
//     · 窝瓜跳跳球僵尸 ZombiePogoballSquash：跳跃节奏是"每次落地 jumpWait--、归零后再随机 2~3"，
//       不是秒级冷却；窝瓜砸地只有 0.25/0.5 秒的动画停留 ⇒ 显示会误导。
//     · 撑杆雪橇车僵尸 ZombieZamboniPolevaulter：撑杆跳是"一次性(_jumpUsed) + 按动画帧推进"，
//       没有秒级计时器。
// ============================================================================

using System;
using System.Reflection;
using Godot;

public sealed partial class HealthCooldownLineEntry
{
	// ---------------------------------------------------------------- 本批私有状态
	// 异常"只报一次"标志（与 _zbAFaultReported / _zbBFaultReported 同款；定义在本 partial 里）
	private bool _zbCFaultReported;
	private bool _zbStaticCFault;

	/// <summary>
	/// C 批（0.33.0 新增 7 只僵尸）的附加行实现点。
	/// 契约 §1：必须是 `partial void`、**不加**访问修饰符、不重复定义已有成员。
	/// </summary>
	partial void CollectZombieCdLinesC(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		if (lines == null || character == null) { return; }
		if (lines.Count >= MaxTotalLines) { return; }

		// ════════════════════════════════════════════════════════════════
		// ① 巨人号飞艇  ZombieGargantuarAirship → TowerDefenseZombieGargantuarAirship
		//    机制：出场时 4 只气球小鬼乘在飞艇上；每 7~10 秒（或砸完一轮植物）投下一只，
		//          投完 4 只后飞艇只剩巨人本体。
		//    证据（Asset\Anime\Character\Zombie\Challenge\GargantuarAirship\Scene\TowerDefenseZombieGargantuarAirship.cs）：
		//          :10  `private int _passengers = 4;`（初始 4 只）
		//          :39  `_timer.Run("Release", GD.RandRange(7.0, 10.0));`（首个空投倒计时）
		//          :54-61 TimerTimeout("Release") ⇒ `_releaseReady = true`
		//          :136-146 AnimeEvent("throw") ⇒ `_passengers--` + ReleasePassenger(balloon:true)
		//          :178 投完一轮再 `_timer.Run("Release", ...)`（循环）
		//    本分支只负责"剩余乘客数"这个**数值行**；
		//    空投倒计时本身是 `character.timer` 的命名计时器 `Release`，
		//    由 TryCollectInfo 的通用通道②显示（本版已给 TimerLabel 补 `Release → 空投`）。
		//    ⚠️ 不在本分支再读一遍 Release 计时器：那会与通道②同屏出现两行同样的字。
		// ════════════════════════════════════════════════════════════════
		try
		{
			if (AClassIs(character, charName, "ZombieGargantuarAirship"))
			{
				FieldInfo fPassengers = ZombieField(character.GetType(), "_passengers");
				if (fPassengers != null && lines.Count < MaxTotalLines)
				{
					int left = (int)ZombieNum(character, fPassengers, 0.0);
					// 0 只时不显示：飞艇已经空投完，玩家看到"乘客 0"只是噪音
					if (left > 0)
					{
						AddLine(lines, "乘客 " + left, ReadyColor);
					}
				}
			}
		}
		catch { }

		// ════════════════════════════════════════════════════════════════
		// ② 幽灵玩偶匣僵尸  ZombieJackGhost → TowerDefenseZombieJackGhost
		//    机制：与玩偶匣僵尸同源——身上仍带着玩偶匣(`hasJackBox`)，9~20 秒后自爆；
		//          处于"幽灵"态（3×3 格内没有光源）时不可被选中/不被子弹检查。
		//    证据（Asset\Anime\Character\Zombie\Challenge\JackGhost\Scene\TowerDefenseZombieJackGhost.cs）：
		//          :87  `public bool hasJackBox = true;`
		//          :91  `public double bombTimer;`
		//          :93  `public double bombTime;`
		//          :95  `public bool explode;`
		//          :168 `bombTime = GD.RandRange(9.0, 20.0);`（随机总时长）
		//          :285-295 场上且未爆 ⇒ `bombTimer += delta * timeScale`，满则 `StartBomb()`
		//          :578-586 StartBomb() ⇒ `explode = true; SendStateEvent("ToBomb")`
		//    ⇒ 显示 `自爆 X.Xs`（青蓝，total = bombTime）
		//    第二段：被魅惑后 40 秒不走就消失
		//          :117 `public double timer;` / :119 `public double time = 40.0;`
		//          :267-277 `if (instance.hypnoses && CanRunAbility())` 时才 `timer += delta*timeScale`，
		//                   满 40 秒且没有"搬运目标"⇒ `Die()`
		//    ⇒ 只在 `timer > 0`（= 确实在魅惑态推进）时显示 `脱离 X.Xs`，正常对局永远不出现。
		//    注：`ghost`（幽灵态）是**状态位**不是计时器 ⇒ 按契约不可显示，不做。
		// ════════════════════════════════════════════════════════════════
		try
		{
			if (AClassIs(character, charName, "ZombieJackGhost"))
			{
				Type t = character.GetType();
				FieldInfo fBombTimer = ZombieField(t, "bombTimer");
				FieldInfo fBombTime = ZombieField(t, "bombTime");
				FieldInfo fExplode = ZombieField(t, "explode");
				FieldInfo fHasBox = ZombieField(t, "hasJackBox");
				bool exploded = ZombieFlag(character, fExplode);
				bool hasBox = (fHasBox == null) || ZombieFlag(character, fHasBox);
				if (!exploded && hasBox && fBombTimer != null && fBombTime != null)
				{
					double total = ZombieNum(character, fBombTime, 0.0);
					double remaining = total - ZombieNum(character, fBombTimer, 0.0);
					if (ZombieCdDisplayable(remaining, total) && lines.Count < MaxTotalLines)
					{
						AddTimer(lines, "自爆 " + remaining.ToString("0.0") + "s", BusyColor, total);
					}
				}

				FieldInfo fGhostTimer = ZombieField(t, "timer");
				FieldInfo fGhostTime = ZombieField(t, "time");
				if (fGhostTimer != null && fGhostTime != null)
				{
					double ghostTotal = ZombieNum(character, fGhostTime, 0.0);
					double ghostElapsed = ZombieNum(character, fGhostTimer, 0.0);
					double ghostRemaining = ghostTotal - ghostElapsed;
					if (ghostElapsed > 0.0 && ZombieCdDisplayable(ghostRemaining, ghostTotal)
						&& lines.Count < MaxTotalLines)
					{
						AddTimer(lines, "脱离 " + ghostRemaining.ToString("0.0") + "s", BusyColor, ghostTotal);
					}
				}
			}
		}
		catch { }

		// ════════════════════════════════════════════════════════════════
		// ③ 不在本文件写分支的 5 只（完整理由见报告；这里留一句话，避免以后误判"漏做"）
		//    · ZombieSeaDemonHP  ：A 批"海妖僵尸"分支按前缀命中（charName.StartsWith("ZombieSeaDemon")），
		//                         其 timer/spawnNext 与海妖僵尸同名同义（15.0 秒）⇒ 已有 `召唤 X.Xs`。
		//    · ZombieCatapultFB  ：通用通道⑤「投石车剩弹」读 character.catapult ⇒ 已有 `剩弹 20/20`。
		//    · ZombieBalloonImp / ZombiePogoballSquash / ZombieZamboniPolevaulter：无秒级计时器（见报告）。 
		// ════════════════════════════════════════════════════════════════
	}

	/// <summary>
	/// 图鉴静态 CD 的 C 批实现点（图鉴不创建运行时实体 ⇒ 只能写配置里的"满 CD"值）。
	/// 语义同 A/B：只填数据、不判开关；`Total = 0`（不参与「只显示 ≥5 秒」）。
	/// 最多 3 行（外层 `AlmanacMaxRows`），这里提前按 2 行挡住。
	/// </summary>
	partial void CollectAlmanacStaticCdC(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		if (lines == null) { return; }
		try
		{
			if (lines.Count >= 2) { return; }

			// ── 巨人号飞艇：[代码] TowerDefenseZombieGargantuarAirship.cs:39/:178
			//    `Run("Release", GD.RandRange(7.0, 10.0))`；ComponentSet 的 TimerDefinition 默认值是 8.0，
			//    会被 Run 覆盖 ⇒ 图鉴写区间 7~10s（与战斗内口径一致：剩余按运行时 wait 值算）。
			if (CStaticIs(charName, saveKey, "ZombieGargantuarAirship"))
			{
				AddLine(lines, "空投 7~10s", ReadyColor);
				return;
			}

			// ── 幽灵玩偶匣僵尸：[代码] TowerDefenseZombieJackGhost.cs:168
			//    `bombTime = GD.RandRange(9.0, 20.0)` ⇒ `自爆 9~20s`
			if (CStaticIs(charName, saveKey, "ZombieJackGhost"))
			{
				AddLine(lines, "自爆 9~20s", ReadyColor);
				return;
			}

			// ── 其余 5 只：
			//    SeaDemonHP 已由 A 批静态表的 `ZombieSeaDemon` 前缀命中（`召唤 15.0s`），
			//    此处**不能**再写一遍，否则图鉴会变成「召唤 15.0s  ·  召唤 15.0s」；
			//    CatapultFB 只有"剩弹"（非计时）；BalloonImp / PogoballSquash / ZamboniPolevaulter 无计时。
		}
		catch { }
	}

	/// <summary>
	/// 图鉴静态表的身份判据：`charName`（`config.characterConfig.name`）或 `saveKey`（卡池键）命中即算。
	/// 精确匹配、区分大小写（与 A/B 批的 `AStaticIs` 语义一致，但**不做前缀匹配**——
	/// 本批要避开 `ZombieSeaDemonHP` 被 `ZombieSeaDemon` 前缀吃掉的情况，前缀匹配只留给 A 批）。
	/// </summary>
	private static bool CStaticIs(string charName, string saveKey, string key)
	{
		try
		{
			if (string.IsNullOrEmpty(key)) { return false; }
			if (!string.IsNullOrEmpty(charName) && string.Equals(charName, key, StringComparison.Ordinal))
			{
				return true;
			}
			return !string.IsNullOrEmpty(saveKey) && string.Equals(saveKey, key, StringComparison.Ordinal);
		}
		catch { return false; }
	}
}
