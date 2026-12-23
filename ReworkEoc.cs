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
        public override string Description => "Eye of Cthulhu 3-Phase Rework (Prismatic BloodShot, Spin Radial Burst, Dash Boost Burst, Stealth Corner Ambush & Frozen Servant Ambush)";
        public override Version Version => new Version(2, 5, 1);

        // Pengaturan Damage Bertahap (Normal 2x | Expert 4x | Master 6x)
        private const int Phase1Damage = 7;                  // ~14 Normal | ~28 Expert | ~42 Master
        private const int Phase2Damage = 9;                  // ~18 Normal | ~36 Expert | ~54 Master
        private const int Phase3Damage = 11;                 // ~22 Normal | ~44 Expert | ~66 Master

        // Pengaturan Umum
        private const float AmbushDistancePx = 30f * 16f;    // 30 tiles (480 px)
        private const int CornerBoltCount = 5;               // Jumlah bolt per sudut (ubah ke 3 kalau dirasa terlalu ramai)
        private const float CornerBoltSpread = 0.22f;        // Sudut sebaran antar bolt
        private readonly Random rng = new Random();

        // Timer (60 tick = 1 detik)
        private const uint Phase1ShootInterval = 7 * 60;     // 7 detik sekali di Fase 1
        private const uint PrismaticHoverTicks = 45;         // 0.75 detik melayang sebelum melesat
        private const uint PrismaticHomingTicks = 60;        // 1 detik homing ringan setelah melesat
        private const uint DarknessDelayTicks = 2 * 60;      // 2 detik jeda setelah Darkness awal
        private const uint CornerStepDelayTicks = 2 * 60;    // 2 detik jeda antar sudut
        private const uint CornerVisibleTicks = 30;          // 0.5 detik EoC terlihat saat nembak di sudut
        private const uint CycleCooldownTicks = 15 * 60;     // 15 detik fase dash sebelum ulangi siklus corner

        // State per NPC (Boss)
        private readonly bool[] phase2Triggered = new bool[Main.maxNPCs];
        private readonly bool[] wasDashing = new bool[Main.maxNPCs];
        private readonly bool[] phase3Active = new bool[Main.maxNPCs];
        private readonly bool[] inCornerSequence = new bool[Main.maxNPCs];
        private readonly bool[] waitingDarkness = new bool[Main.maxNPCs];
        private readonly int[] cornerIndex = new int[Main.maxNPCs];
        private readonly Vector2[] lockedCornerPos = new Vector2[Main.maxNPCs];

        private readonly uint[] nextShootTick = new uint[Main.maxNPCs];
        private readonly uint[] ambushTimer = new uint[Main.maxNPCs];
        private readonly uint[] hideAgainTick = new uint[Main.maxNPCs];

        // State untuk Servant of Cthulhu di Fase 3 (diam saat dash -> ngejar 2x setelah dash selesai)
        private readonly bool[] servantWaiting = new bool[Main.maxNPCs];
        private readonly bool[] servantCharging = new bool[Main.maxNPCs];
        private readonly int[] servantTarget = new int[Main.maxNPCs];

        // State untuk Prismatic BloodShot (hover -> launch -> homing ringan)
        private readonly bool[] isDelayedBolt = new bool[Main.maxProjectiles];
        private readonly uint[] launchTick = new uint[Main.maxProjectiles];
        private readonly uint[] homingEndTick = new uint[Main.maxProjectiles];
        private readonly int[] boltTarget = new int[Main.maxProjectiles];

        // State untuk mengunci BloodShot biasa agar tetap lurus (lawan gravitasi client)
        private readonly bool[] keepStraight = new bool[Main.maxProjectiles];
        private readonly Vector2[] straightVelocity = new Vector2[Main.maxProjectiles];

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
            lockedCornerPos[idx] = Vector2.Zero;
            nextShootTick[idx] = 0;
            ambushTimer[idx] = 0;
            hideAgainTick[idx] = 0;

            servantWaiting[idx] = false;
            servantCharging[idx] = false;
            servantTarget[idx] = -1;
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

        private void SpawnBloodShot(NPC boss, Vector2 velocity, int damage = Phase1Damage)
        {
            int proj = Projectile.NewProjectile(
                null,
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
                Main.projectile[proj].aiStyle = 0;
                Main.projectile[proj].tileCollide = false;
                keepStraight[proj] = true;
                straightVelocity[proj] = velocity;
                NetMessage.SendData(27, -1, -1, null, proj);
            }
        }

        private void SpawnPrismaticBloodBolts(NPC boss, Player target)
        {
            int count = rng.Next(3, 6);
            float radius = 96f;
            float step = MathHelper.TwoPi / count;
            float baseAngle = (float)(rng.NextDouble() * MathHelper.TwoPi);

            for (int k = 0; k < count; k++)
            {
                Vector2 offset = new Vector2(radius, 0f).RotatedBy(baseAngle + (step * k));
                Vector2 spawnPos = boss.Center + offset;

                int projIdx = Projectile.NewProjectile(
                    null,
                    spawnPos.X,
                    spawnPos.Y,
                    0f,
                    0f,
                    ProjectileID.BloodShot,
                    Phase1Damage,
                    1f,
                    Main.myPlayer
                );

                if (projIdx >= 0 && projIdx < Main.maxProjectiles)
                {
                    Main.projectile[projIdx].aiStyle = 0;
                    Main.projectile[projIdx].tileCollide = false;
                    isDelayedBolt[projIdx] = true;
                    keepStraight[projIdx] = false;
                    launchTick[projIdx] = Main.GameUpdateCount + PrismaticHoverTicks;
                    homingEndTick[projIdx] = 0;
                    boltTarget[projIdx] = target.whoAmI;
                    NetMessage.SendData(27, -1, -1, null, projIdx);
                }
            }
        }

        private void UpdateProjectiles()
        {
            for (int p = 0; p < Main.maxProjectiles; p++)
            {
                if (!isDelayedBolt[p] && homingEndTick[p] == 0 && !keepStraight[p]) continue;

                Projectile proj = Main.projectile[p];
                if (proj == null || !proj.active || proj.type != ProjectileID.BloodShot)
                {
                    isDelayedBolt[p] = false;
                    homingEndTick[p] = 0;
                    keepStraight[p] = false;
                    continue;
                }

                // Jaga proyektil biasa tetap lurus (lawan gravitasi AI bawaan di client)
                if (keepStraight[p])
                {
                    proj.velocity = straightVelocity[p];
                    if (Main.GameUpdateCount % 4 == 0)
                    {
                        proj.netUpdate = true;
                        NetMessage.SendData(27, -1, -1, null, p);
                    }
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
                        // Selesai homing -> kunci arah lurus supaya tidak jatuh kena gravitasi
                        homingEndTick[p] = 0;
                        keepStraight[p] = true;
                        straightVelocity[p] = proj.velocity;
                    }
                }
            }
        }
        private void SpawnFrozenServant(NPC boss, Player target)
        {
            int idx = NPC.NewNPC(
                null,
                (int)boss.Center.X,
                (int)boss.Center.Y,
                NPCID.ServantofCthulhu
            );

            if (idx >= 0 && idx < Main.maxNPCs)
            {
                NPC servant = Main.npc[idx];
                servant.velocity = Vector2.Zero;
                servant.noTileCollide = true;
                servantWaiting[idx] = true;
                servantCharging[idx] = false;
                servantTarget[idx] = target.whoAmI;
                servant.netUpdate = true;
                NetMessage.SendData(23, -1, -1, null, idx);
            }
        }

        private void ReleaseServants(Player target)
        {
            for (int s = 0; s < Main.maxNPCs; s++)
            {
                if (!servantWaiting[s]) continue;

                NPC servant = Main.npc[s];
                if (servant == null || !servant.active || servant.type != NPCID.ServantofCthulhu)
                {
                    servantWaiting[s] = false;
                    continue;
                }

                servantWaiting[s] = false;
                servantCharging[s] = true;
                servantTarget[s] = target.whoAmI;
            }
        }

        private void UpdateServants()
        {
            for (int s = 0; s < Main.maxNPCs; s++)
            {
                if (!servantWaiting[s] && !servantCharging[s]) continue;

                NPC servant = Main.npc[s];
                if (servant == null || !servant.active || servant.type != NPCID.ServantofCthulhu)
                {
                    servantWaiting[s] = false;
                    servantCharging[s] = false;
                    continue;
                }

                if (servantWaiting[s])
                {
                    servant.velocity = Vector2.Zero;
                    if (Main.GameUpdateCount % 6 == 0)
                    {
                        servant.netUpdate = true;
                        NetMessage.SendData(23, -1, -1, null, s);
                    }
                }
                else if (servantCharging[s])
                {
                    int tIdx = servantTarget[s];
                    if (tIdx >= 0 && tIdx < Main.maxPlayers && Main.player[tIdx].active && !Main.player[tIdx].dead)
                    {
                        Vector2 dir = Main.player[tIdx].Center - servant.Center;
                        if (dir.LengthSquared() > 1f)
                        {
                            dir.Normalize();
                            servant.velocity = dir * 11f;
                            if (Main.GameUpdateCount % 4 == 0)
                            {
                                servant.netUpdate = true;
                                NetMessage.SendData(23, -1, -1, null, s);
                            }
                        }
                    }
                }
            }
        }

        private void FireAimedBurst(NPC boss, Player target, int count, float speed, float spreadRadians, int damage)
        {
            Vector2 dir = target.Center - boss.Center;
            if (dir.LengthSquared() < 1f) dir = new Vector2(1f, 0f);
            dir.Normalize();

            if (count == 1)
            {
                SpawnBloodShot(boss, dir * speed, damage);
                return;
            }

            float startAngle = -spreadRadians * (count - 1) / 2f;
            for (int c = 0; c < count; c++)
            {
                Vector2 vel = dir.RotatedBy(startAngle + (spreadRadians * c)) * speed;
                SpawnBloodShot(boss, vel, damage);
            }
        }

        private void FireDashBoostBurst(NPC boss)
        {
            int count = rng.Next(4, 6);
            Vector2 backDir = -boss.velocity;
            if (backDir.LengthSquared() < 1f) backDir = new Vector2(-1f, 0f);
            backDir.Normalize();

            float speed = 5.5f;
            float spreadRadians = 0.25f;

            float startAngle = -spreadRadians * (count - 1) / 2f;
            for (int c = 0; c < count; c++)
            {
                Vector2 vel = backDir.RotatedBy(startAngle + (spreadRadians * c)) * speed;
                SpawnBloodShot(boss, vel, Phase2Damage);
            }
        }

        private void FireRadialBurst(NPC boss, int count, float speed, int damage)
        {
            float step = MathHelper.TwoPi / count;
            for (int k = 0; k < count; k++)
            {
                Vector2 vel = new Vector2(speed, 0f).RotatedBy(step * k);
                SpawnBloodShot(boss, vel, damage);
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

        private void ClearDarknessNearby(NPC boss)
        {
            foreach (TSPlayer tsP in TShock.Players)
            {
                if (tsP == null || !tsP.Active || tsP.Dead) continue;
                if (Vector2.Distance(tsP.TPlayer.Center, boss.Center) <= 2200f)
                {
                    tsP.SetBuff(BuffID.Darkness, 0);
                }
            }
        }

        private void SetBossVisibility(NPC boss, bool visible)
        {
            boss.alpha = visible ? 0 : 255;
            boss.netUpdate = true;
            NetMessage.SendData(23, -1, -1, null, boss.whoAmI);
        }

        private void OnGameUpdate(EventArgs args)
        {
            UpdateProjectiles();
            UpdateServants();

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
                // TRANSISI FASE 2: Tepat saat EoC mulai berputar (ai[0] >= 1f)
                // =========================================================
                if (!phase2Triggered[i] && npc.ai[0] >= 1f)
                {
                    phase2Triggered[i] = true;
                    FireRadialBurst(npc, 8, 6.5f, Phase2Damage);
                    SendCombatText("⚠ PHASE 2: RAGE", Color.OrangeRed, new Vector2(npc.Center.X, npc.Top.Y - 30f));
                }

                // =========================================================
                // FASE 1 (Sebelum EoC mulai berputar): 3-5 Prismatic BloodShot tiap 7 detik
                // =========================================================
                if (!phase2Triggered[i])
                {
                    if (Main.GameUpdateCount >= nextShootTick[i])
                    {
                        nextShootTick[i] = Main.GameUpdateCount + Phase1ShootInterval;
                        SpawnPrismaticBloodBolts(npc, target);
                    }
                    continue;
                }

                // =========================================================
                // FASE 2 (Setelah mulai berputar sampai HP > 20%): Ledakan 4-5 BloodShot di awal dash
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
                // FASE 3 / KRITIS (<= 20% HP): Stealth Corner Ambush + Frozen Servant Dash
                // =========================================================
                if (!phase3Active[i])
                {
                    phase3Active[i] = true;
                    waitingDarkness[i] = true;
                    inCornerSequence[i] = false;
                    cornerIndex[i] = 0;
                    lockedCornerPos[i] = npc.Center;
                    ambushTimer[i] = Main.GameUpdateCount + DarknessDelayTicks;

                    npc.velocity = Vector2.Zero;
                    SetBossVisibility(npc, false);
                    ApplyDarknessNearby(npc, 900);
                    SendCombatText("👁 ...IT SEES YOU", Color.Crimson, new Vector2(npc.Center.X, npc.Top.Y - 30f));
                    continue;
                }

                if (waitingDarkness[i] || inCornerSequence[i])
                {
                    // Paksa diam total & tahan AI dash bawaan
                    npc.Center = lockedCornerPos[i];
                    npc.velocity = Vector2.Zero;
                    npc.ai[1] = 0f;
                    npc.ai[2] = 0f;
                    npc.ai[3] = 0f;

                    if (Main.GameUpdateCount % 2 == 0)
                    {
                        npc.netUpdate = true;
                        NetMessage.SendData(23, -1, -1, null, npc.whoAmI);
                    }

                    if (hideAgainTick[i] > 0 && Main.GameUpdateCount >= hideAgainTick[i])
                    {
                        hideAgainTick[i] = 0;
                        SetBossVisibility(npc, false);
                    }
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
                    ApplyDarknessNearby(npc, 300);

                    Vector2 offset = Corners[cornerIndex[i]] * AmbushDistancePx;
                    lockedCornerPos[i] = target.Center + offset;
                    npc.Center = lockedCornerPos[i];
                    npc.velocity = Vector2.Zero;
                    npc.ai[1] = 0f;
                    npc.ai[2] = 0f;
                    SetBossVisibility(npc, true);
                    hideAgainTick[i] = Main.GameUpdateCount + CornerVisibleTicks;

                    FireAimedBurst(npc, target, CornerBoltCount, 9f, CornerBoltSpread, Phase3Damage);

                    cornerIndex[i]++;
                    if (cornerIndex[i] >= Corners.Length)
                    {
                        inCornerSequence[i] = false;
                        cornerIndex[i] = 0;
                        hideAgainTick[i] = 0;
                        wasDashing[i] = false;
                        SetBossVisibility(npc, true);
                        ClearDarknessNearby(npc);
                        ambushTimer[i] = Main.GameUpdateCount + CycleCooldownTicks;
                    }
                    else
                    {
                        ambushTimer[i] = Main.GameUpdateCount + CornerStepDelayTicks;
                    }
                }
                else if (!inCornerSequence[i] && !waitingDarkness[i])
                {
                    if (Main.GameUpdateCount < ambushTimer[i])
                    {
                        bool isDashingNow = npc.velocity.Length() >= 10f;

                        if (isDashingNow && !wasDashing[i])
                        {
                            SpawnFrozenServant(npc, target);
                        }

                        wasDashing[i] = isDashingNow;
                    }
                    else
                    {
                        ReleaseServants(target);

                        waitingDarkness[i] = true;
                        wasDashing[i] = false;
                        lockedCornerPos[i] = npc.Center;
                        ambushTimer[i] = Main.GameUpdateCount + DarknessDelayTicks;
                        npc.velocity = Vector2.Zero;
                        SetBossVisibility(npc, false);
                        ApplyDarknessNearby(npc, 900);
                    }
                }
            }
        }
    }
}
