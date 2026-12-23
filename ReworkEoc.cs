using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using TerrariaApi.Server;
using TShockAPI;

namespace ReworkEoc
{
    [ApiVersion(2, 1)]
    public class ReworkEoc : TerrariaPlugin
    {
        public override string Name => "ReworkEoc";
        public override string Author => "Kamu";
        public override string Description => "Eye of Cthulhu 3-Phase Rework (Prismatic BloodShot, Radial Burst, Dash Boost Burst, 4-Corner Ambush)";
        public override Version Version => new Version(2, 2, 0);

        // Pengaturan Umum
        private const int BloodShotDamage = 18;
        private const float AmbushDistancePx = 30f * 16f;    // 30 tiles (480 px)
        private readonly Random rng = new Random();

        // Timer (60 tick = 1 detik)
        private const uint Phase1ShootInterval = 7 * 60;     // 7 detik sekali di Fase 1
        private const uint PrismaticHoverTicks = 45;         // 0.75 detik melayang sebelum melesat
        private const uint PrismaticHomingTicks = 60;        // 1 detik homing ringan setelah melesat
        private const uint DarknessDelayTicks = 2 * 60;      // 2 detik jeda setelah Darkness
        private const uint CornerStepDelayTicks = 3 * 60;    // 3 detik jeda antar sudut
        private const uint CycleCooldownTicks = 15 * 60;     // 15 detik sebelum ulangi siklus

        // State per NPC
        private readonly bool[] phase2Triggered = new bool[Main.maxNPCs];
        private readonly bool[] wasDashing = new bool[Main.maxNPCs];
        private readonly bool[] phase3Active = new bool[Main.maxNPCs];
        private readonly bool[] inCornerSequence = new bool[Main.maxNPCs];
        private readonly bool[] waitingDarkness = new bool[Main.maxNPCs];
        private readonly int[] cornerIndex = new int[Main.maxNPCs];

        private readonly uint[] nextShootTick = new uint[Main.maxNPCs];
        private readonly uint[] ambushTimer = new uint[Main.maxNPCs];

        // State untuk Prismatic BloodShot (hover -> launch -> homing ringan)
        private readonly bool[] isDelayedBolt = new bool[Main.maxProjectiles];
        private readonly uint[] launchTick = new uint[Main.maxProjectiles];
        private readonly uint[] homingEndTick = new uint[Main.maxProjectiles];
        private readonly int[] boltTarget = new int[Main.maxProjectiles];

        // Urutan sudut: Kiri Atas -> Kanan Atas -> Kanan Bawah -> Kiri Bawah
        private static readonly Vector2[] Corners = new Vector2[]
        {
            new Vector2(-1f, -1f),
            new Vector2(1f, -1f),
            new Vector2(1f, 1f),
            new Vector2(-1f, 1f)
        };

        public ReworkEoc(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
            base.Dispose(disposing);
        }

        private void ResetState(int idx)
        {
            phase2Triggered[idx] = false;
            wasDashing[idx] = false;
            phase3Active[idx] = false;
            inCornerSequence[idx] = false;
            waitingDarkness[idx] = false;
            cornerIndex[idx] = 0;
            nextShootTick[idx] = 0;
            ambushTimer[idx] = 0;
        }

        private void SendCombatText(string text, Color color, Vector2 position)
        {
            NetMessage.SendData(
                119, -1, -1,
                NetworkText.FromLiteral(text),
                (int)color.PackedValue,
                position.X,
                position.Y
            );
        }

        private void SpawnBloodShot(NPC boss, Vector2 velocity, int damage = BloodShotDamage)
        {
            int proj = Projectile.NewProjectile(
                boss.GetProjectileSource_FromThis(),
                boss.Center.X,
                boss.Center.Y,
                velocity.X,
                velocity.Y,
                ProjectileID.BloodShot,
                damage,
                1f,
                Main.myPlayer
            );
            if (proj >= 0 && proj < Main.maxProjectiles)
            {
                NetMessage.SendData(27, -1, -1, null, proj);
            }
        }

        private void SpawnPrismaticBloodBolts(NPC boss, Player target)
        {
            // Random 3 sampai 5 proyektil
            int count = rng.Next(3, 6);
            float radius = 96f; // Jarak melayang di sekeliling EoC (6 tiles)
            float step = MathHelper.TwoPi / count;
            float baseAngle = (float)(rng.NextDouble() * MathHelper.TwoPi);

            for (int k = 0; k < count; k++)
            {
                Vector2 offset = new Vector2(radius, 0f).RotatedBy(baseAngle + (step * k));
                Vector2 spawnPos = boss.Center + offset;

                int projIdx = Projectile.NewProjectile(
                    boss.GetProjectileSource_FromThis(),
                    spawnPos.X,
                    spawnPos.Y,
                    0f,
                    0f,
                    ProjectileID.BloodShot,
                    BloodShotDamage,
                    1f,
                    Main.myPlayer
                );

                if (projIdx >= 0 && projIdx < Main.maxProjectiles)
                {
                    isDelayedBolt[projIdx] = true;
                    launchTick[projIdx] = Main.GameUpdateCount + PrismaticHoverTicks;
                    homingEndTick[projIdx] = 0;
                    boltTarget[projIdx] = target.whoAmI;
                    NetMessage.SendData(27, -1, -1, null, projIdx);
                }
            }
        }

        private void UpdatePrismaticBolts()
        {
            for (int p = 0; p < Main.maxProjectiles; p++)
            {
                if (!isDelayedBolt[p] && homingEndTick[p] == 0) continue;

                Projectile proj = Main.projectile[p];
                if (proj == null || !proj.active || proj.type != ProjectileID.BloodShot)
                {
                    isDelayedBolt[p] = false;
                    homingEndTick[p] = 0;
                    continue;
                }

                // Tahap 1: Selesai melayang -> melesat cepat ke arah pemain
                if (isDelayedBolt[p] && Main.GameUpdateCount >= launchTick[p])
                {
                    isDelayedBolt[p] = false;
                    homingEndTick[p] = Main.GameUpdateCount + PrismaticHomingTicks;

                    int tIdx = boltTarget[p];
                    if (tIdx >= 0 && tIdx < Main.maxPlayers && Main.player[tIdx].active && !Main.player[tIdx].dead)
                    {
                        Vector2 dir = Main.player[tIdx].Center - proj.Center;
                        if (dir.LengthSquared() < 1f) dir = new Vector2(1f, 0f);
                        dir.Normalize();

                        proj.velocity = dir * 13f;
                        proj.netUpdate = true;
                        NetMessage.SendData(27, -1, -1, null, p);
                    }
                    continue;
                }

                // Tahap 2: Homing ringan selama 1 detik pertama (update tiap 6 tick)
                if (!isDelayedBolt[p] && homingEndTick[p] > 0)
                {
                    if (Main.GameUpdateCount < homingEndTick[p])
                    {
                        if (Main.GameUpdateCount % 6 == 0)
                        {
                            int tIdx = boltTarget[p];
                            if (tIdx >= 0 && tIdx < Main.maxPlayers && Main.player[tIdx].active && !Main.player[tIdx].dead)
                            {
                                Vector2 toPlayer = Main.player[tIdx].Center - proj.Center;
                                if (toPlayer.LengthSquared() > 1f)
                                {
                                    toPlayer.Normalize();
                                    proj.velocity = Vector2.Lerp(proj.velocity, toPlayer * 13f, 0.12f);
                                    proj.netUpdate = true;
                                    NetMessage.SendData(27, -1, -1, null, p);
                                }
                            }
                        }
                    }
                    else
                    {
                        homingEndTick[p] = 0; // Selesai homing, lanjut lurus
                    }
                }
            }
        }

        private void FireAimedBurst(NPC boss, Player target, int count, float speed, float spreadRadians)
        {
            Vector2 dir = target.Center - boss.Center;
            if (dir.LengthSquared() < 1f) dir = new Vector2(1f, 0f);
            dir.Normalize();

            if (count == 1)
            {
                SpawnBloodShot(boss, dir * speed);
                return;
            }

            float startAngle = -spreadRadians * (count - 1) / 2f;
            for (int c = 0; c < count; c++)
            {
                Vector2 vel = dir.RotatedBy(startAngle + (spreadRadians * c)) * speed;
                SpawnBloodShot(boss, vel);
            }
        }

        private void FireDashBoostBurst(NPC boss)
        {
            int count = rng.Next(4, 6); // 4 atau 5 proyektil
            Vector2 backDir = -boss.velocity;
            if (backDir.LengthSquared() < 1f) backDir = new Vector2(-1f, 0f);
            backDir.Normalize();

            float speed = 5.5f;          // Kecepatan semburan ke belakang
            float spreadRadians = 0.25f; // Lebar sebaran antar proyektil

            float startAngle = -spreadRadians * (count - 1) / 2f;
            for (int c = 0; c < count; c++)
            {
                Vector2 vel = backDir.RotatedBy(startAngle + (spreadRadians * c)) * speed;
                SpawnBloodShot(boss, vel, BloodShotDamage - 4);
            }
        }

        private void FireRadialBurst(NPC boss, int count, float speed)
        {
            float step = MathHelper.TwoPi / count;
            for (int k = 0; k < count; k++)
            {
                Vector2 vel = new Vector2(speed, 0f).RotatedBy(step * k);
                SpawnBloodShot(boss, vel);
            }
        }

        private void ApplyDarknessNearby(NPC boss, int durationTicks)
        {
            foreach (TSPlayer tsP in TShock.Players)
            {
                if (tsP == null || !tsP.Active || tsP.Dead) continue;
                if (Vector2.Distance(tsP.TPlayer.Center, boss.Center) <= 1800f)
                {
                    tsP.SetBuff(BuffID.Darkness, durationTicks);
                }
            }
        }

        private void OnGameUpdate(EventArgs args)
        {
            UpdatePrismaticBolts();

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (npc == null || !npc.active || npc.type != NPCID.EyeofCthulhu)
                {
                    ResetState(i);
                    continue;
                }

                npc.TargetClosest(true);
                if (npc.target < 0 || npc.target >= Main.maxPlayers) continue;
                Player target = Main.player[npc.target];
                if (target == null || !target.active || target.dead) continue;

                float hpRatio = (float)npc.life / Math.Max(1, npc.lifeMax);

                // =========================================================
                // FASE 1 (100% - 50% HP): 3-5 Prismatic BloodShot tiap 7 detik
                // =========================================================
                if (hpRatio > 0.5f)
                {
                    if (Main.GameUpdateCount >= nextShootTick[i])
                    {
                        nextShootTick[i] = Main.GameUpdateCount + Phase1ShootInterval;
                        SpawnPrismaticBloodBolts(npc, target);
                    }
                    continue;
                }

                // =========================================================
                // TRANSISI FASE 2 (Tepat saat HP <= 50%)
                // =========================================================
                if (!phase2Triggered[i])
                {
                    phase2Triggered[i] = true;
                    FireRadialBurst(npc, 8, 6.5f);
                    SendCombatText("⚠ PHASE 2: RAGE", Color.OrangeRed, new Vector2(npc.Center.X, npc.Top.Y - 30f));
                }

                // =========================================================
                // FASE 2 (50% - 20% HP): Ledakan 4-5 BloodShot di awal dash
                // =========================================================
                if (hpRatio > 0.2f)
                {
                    bool isDashingNow = npc.velocity.Length() >= 10f;

                    if (isDashingNow && !wasDashing[i])
                    {
                        FireDashBoostBurst(npc);
                    }

                    wasDashing[i] = isDashingNow;
                    continue;
                }

                // =========================================================
                // FASE 3 / KRITIS (<= 20% HP): Darkness + 4 Corner Ambush
                // =========================================================
                if (!phase3Active[i])
                {
                    phase3Active[i] = true;
                    waitingDarkness[i] = true;
                    inCornerSequence[i] = false;
                    cornerIndex[i] = 0;
                    ambushTimer[i] = Main.GameUpdateCount + DarknessDelayTicks;

                    ApplyDarknessNearby(npc, 180);
                    SendCombatText("👁 ...IT SEES YOU", Color.Crimson, new Vector2(npc.Center.X, npc.Top.Y - 30f));
                    continue;
                }

                if (waitingDarkness[i] && Main.GameUpdateCount >= ambushTimer[i])
                {
                    waitingDarkness[i] = false;
                    inCornerSequence[i] = true;
                    cornerIndex[i] = 0;
                    ambushTimer[i] = Main.GameUpdateCount;
                }

                if (inCornerSequence[i] && Main.GameUpdateCount >= ambushTimer[i])
                {
                    Vector2 offset = Corners[cornerIndex[i]] * AmbushDistancePx;
                    npc.Center = target.Center + offset;
                    npc.velocity = Vector2.Zero;
                    npc.netUpdate = true;
                    NetMessage.SendData(23, -1, -1, null, npc.whoAmI);

                    FireAimedBurst(npc, target, 3, 9f, 0.18f);

                    cornerIndex[i]++;
                    if (cornerIndex[i] >= Corners.Length)
                    {
                        inCornerSequence[i] = false;
                        cornerIndex[i] = 0;
                        ambushTimer[i] = Main.GameUpdateCount + CycleCooldownTicks;
                    }
                    else
                    {
                        ambushTimer[i] = Main.GameUpdateCount + CornerStepDelayTicks;
                    }
                }
                else if (!inCornerSequence[i] && !waitingDarkness[i] && Main.GameUpdateCount >= ambushTimer[i])
                {
                    waitingDarkness[i] = true;
                    ambushTimer[i] = Main.GameUpdateCount + DarknessDelayTicks;
                    ApplyDarknessNearby(npc, 180);
                }
            }
        }
    }
}
