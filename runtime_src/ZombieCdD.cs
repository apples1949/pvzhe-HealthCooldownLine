// ============================================================================
//  ZombieCdD.cs —— 0.34.0 新增 6 只僵尸的专属 CD / 数值显示（partial class 的一部分）
//
//  所属：mods\HealthCooldownLine（v1.30.0 起）
//  背景：0.34.0 新增 6 只僵尸（清单来源 = `Asset\Config\Save\TowerDefensePacketInit.json`
//        0.33→0.34 键差集）：ZombieNormalPeashooterZ / ZombieNormalSunflowerZ /
//        ZombieNormalWallnutZ / ZombiePolestrikerFireSnowPeaG / ZombieZamboniFB / ZombieZamboniSR。
//
//  ── 逐只结论（证据见行内注释；运行/图鉴两条通道分开）────────────────
//   🆕 本文件新增运行时分支（1 只）：
//     · 冲锋橄榄冰车僵尸 ZombieZamboniFB —— `_entryTime` 累计到 10 秒进入冲锋
//       ⇒ `冲锋 X.Xs`（到点行自动消失，不写"就绪"）。
//   ♻ 既有通道已覆盖（不重复写，原因见注释）：
//     · 僵尸豌豆射手 ZombieNormalPeashooterZ —— 命名计时器 `Spawn` 10 秒，走通用通道② `生成 X.Xs`
//     · 僵尸向日葵 ZombieNormalSunflowerZ —— `Spawn` 10 秒（生成）+ ProduceComponent 10 秒（产脑光），
//       分别走通用通道② 与 ②.9（②.9 本次补 `BrainSun → 脑光` 标签）
//     · 僵尸坚果 ZombieNormalWallnutZ —— `Spawn` 10 秒，走通用通道② `生成 X.Xs`
//   ❌ 判为"不可显示"（2 只，理由与 C 批同款）：
//     · 冰火机枪冲锋撑杆僵尸 ZombiePolestrikerFireSnowPeaG：无 CharacterTimerComponent；
//       撑杆跳是一次性状态 + 0.5s 动画帧推进（触发判据是随机 2 物理帧），无秒级冷却；
//       射速 1.5s 属连续射击节奏（v1.27.0 口径：僵尸设计射速不做行）。
//     · 钢刺冰车僵尸 ZombieZamboniSR：无计时组件；`_crushDelay=0.12s` 只是每次碾压去抖，
//       速度随血量/受击点连续变化（不是倒计时）；破轮自爆是一次性状态。
//
//  ── 契约（与 A/B/C 批完全一致）────────────────────────────────────────
//   · 与 `HealthCooldownLineEntry.cs` 是同一个类 ⇒ `AddLine` / `AddTimer` / `BusyColor` /
//     `ReadyColor` / `MaxTotalLines` / `AClassIs` / `ZombieField` / `ZombieNum` /
//     `ZombieCdDisplayable` 直接可用，绝不重复定义。
//   · 实现点必须是 `partial void`，不加访问修饰符；每个分支自己 try/catch。
// ============================================================================

using System;
using System.Reflection;
using Godot;

public sealed partial class HealthCooldownLineEntry
{
	private bool _zbDFaultReported;
	private bool _zbStaticDFault;

	/// <summary>D 批（0.34.0 新增 6 只僵尸）的战斗内附加行实现点。</summary>
	partial void CollectZombieCdLinesD(ComponentManager cm, TowerDefenseCharacter character,
		string charName, System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		if (lines == null || character == null) { return; }
		if (lines.Count >= MaxTotalLines) { return; }

		// ════════════════════════════════════════════════════════════════
		// ① 冲锋橄榄冰车僵尸 ZombieZamboniFB → TowerDefenseZombieZamboniFB
		//    机制：进入草坪后先以 0.25 倍速驶入并累计 `_entryTime`，满 10 秒切 Ready→Start→Dash
		//          以 5 倍速冲锋；撞击同一目标最多 3 次（每次 0.12s 间隔）后进入巡航。
		//    证据（unpack\Asset\Anime\Character\Zombie\Challenge\ZamboniFB\Scene\TowerDefenseZombieZamboniFB.cs）：
		//          :48   `private double _entryTime;`
		//          :349  `_entryTime += delta * timeScale;`
		//          :350  `if (_entryTime >= 10.0) { SendStateEvent("ToReady"); return; }`
		//          :113-128 MoveScale：start/dash=5.0、cruise=1.0、其余 0.25
		//    该僵尸组件集只有 AttackComponent、没有 CharacterTimerComponent ⇒ 只能读私有字段 +
		//    常量 10.0；`ZombieCdDisplayable(rem,total)` 在 rem≤0 时自动不显示 ⇒ 冲锋开始后行消失。
		// ════════════════════════════════════════════════════════════════
		try
		{
			if (AClassIs(character, charName, "ZombieZamboniFB"))
			{
				FieldInfo fEntry = ZombieField(character.GetType(), "_entryTime");
				if (fEntry != null && lines.Count < MaxTotalLines)
				{
					const double total = 10.0;
					double rem = total - ZombieNum(character, fEntry, 0.0);
					if (ZombieCdDisplayable(rem, total))
					{
						AddTimer(lines, "冲锋 " + rem.ToString("0.0") + "s", BusyColor, total);
					}
				}
			}
		}
		catch { }

		// ── 其余 5 只：见文件头结论（3 只走通用通道、2 只不可显示）──
	}

	/// <summary>
	/// D 批的图鉴静态实现点：图鉴没有运行时实体 ⇒ 只能写配置/代码里的"满 CD"值，`Total = 0`。
	/// 语义同 A/B/C：只填数据、不判开关；最多 2 行（外层 `AlmanacMaxRows=3`）。
	/// </summary>
	partial void CollectAlmanacStaticCdD(string charName, string saveKey,
		System.Collections.Generic.List<(string Text, Color Color, double Total)> lines)
	{
		if (lines == null) { return; }
		try
		{
			if (lines.Count >= 2) { return; }

			// 僵尸豌豆射手：Spawn 10.0s（TowerDefenseZombieNormalPeashooterZ.cs:19/:76/:86）
			if (DStaticIs(charName, saveKey, "ZombieNormalPeashooterZ"))
			{
				AddLine(lines, "生成 10.0s", ReadyColor);
				return;
			}

			// 僵尸向日葵：产脑光 10.0s（ProduceComponentDefinition produceType=BrainSun, interval=10）
			//             + 生成 10.0s（Spawn 计时器）
			if (DStaticIs(charName, saveKey, "ZombieNormalSunflowerZ"))
			{
				AddLine(lines, "产脑光 10.0s", ReadyColor);
				if (lines.Count < 2) { AddLine(lines, "生成 10.0s", ReadyColor); }
				return;
			}

			// 僵尸坚果：Spawn 10.0s（TowerDefenseZombieNormalWallnutZ.cs:24/:78/:85）
			if (DStaticIs(charName, saveKey, "ZombieNormalWallnutZ"))
			{
				AddLine(lines, "生成 10.0s", ReadyColor);
				return;
			}

			// 冲锋橄榄冰车：驶入 10.0s 后冲锋（TowerDefenseZombieZamboniFB.cs:350 字面量 10.0）
			if (DStaticIs(charName, saveKey, "ZombieZamboniFB"))
			{
				AddLine(lines, "冲锋 10.0s", ReadyColor);
				return;
			}

			// 其余 2 只（PolestrikerFireSnowPeaG / ZamboniSR）：无秒级计时，不写。
		}
		catch { }
	}

	/// <summary>图鉴静态表的身份判据：`charName` 或 `saveKey` 精确命中（与 C 批 `CStaticIs` 同语义）。</summary>
	private static bool DStaticIs(string charName, string saveKey, string key)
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
