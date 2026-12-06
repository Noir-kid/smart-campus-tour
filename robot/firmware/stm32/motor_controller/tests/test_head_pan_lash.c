/* Host test cho bu do ro hop so PAN khi doi chieu (HEAD_PAN_BACKLASH_CDEG).
 *
 * Build voi HEAD_PAN_BACKLASH_CDEG > 0 (scripts/verify.sh dat 150 = 1.5 do):
 *   gcc -std=gnu11 -DHEAD_PAN_BACKLASH_CDEG=150 -I tests/stubs -I Core/Inc \
 *       tests/test_head_pan_lash.c Core/Src/head/head_core.c -lm
 *
 * Mo hinh khe ro that tren truc PAN: dem xung STEP -> vi tri mat rang duong cua
 * motor g_mesh; mat rang am cao hon g_play; dau g_head chi di khi bi mat rang day
 * (truc thang dung, khong co trong luc ep ve phia nao). Moi test so goc DAU THAT
 * voi goc lenh va voi goc firmware bao (pan_cdeg). */
#include "head/head_core.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

int g_irq_disabled = 0;

static int g_fail = 0;
#define CHECK(cond, msg) do { if (!(cond)) { g_fail++; printf("  FAIL %s   (%s:%d)\n", msg, __FILE__, __LINE__); } \
                              else { printf("  ok   %s\n", msg); } } while (0)

enum { SIG_STEP, SIG_DIR, SIG_EN, SIG_N };
static GPIO_TypeDef g_port[2][SIG_N];
static int g_level[2][SIG_N];
static long g_edges[2];
static uint32_t g_ms;

static const HeadAxisPins PAN_PINS  = { &g_port[0][SIG_STEP], 1U, &g_port[0][SIG_DIR], 1U, 0U, &g_port[0][SIG_EN], 1U };
static const HeadAxisPins TILT_PINS = { &g_port[1][SIG_STEP], 1U, &g_port[1][SIG_DIR], 1U, 0U, &g_port[1][SIG_EN], 1U };

/* Khe ro that (xung) va trang thai co khi cua truc PAN. */
static long g_play, g_mesh, g_head;

static int apply(int a, int s)
{
	uint32_t v = g_port[a][s].BSRR;
	int rose = 0;
	if (v & 1U) { rose = !g_level[a][s]; g_level[a][s] = 1; }
	if (v & (1U << 16)) { g_level[a][s] = 0; }
	g_port[a][s].BSRR = 0;
	return rose;
}

static void tick(void)
{
	HeadCore_HandleTick();
	for (int a = 0; a < 2; a++)
	{
		apply(a, SIG_DIR);
		apply(a, SIG_EN);
		if (apply(a, SIG_STEP))
		{
			g_edges[a]++;
			if (a == 0)
			{
				g_mesh += g_level[0][SIG_DIR] ? 1 : -1;
				if (g_head < g_mesh) g_head = g_mesh;                     /* mat duong day dau */
				if (g_head > g_mesh + g_play) g_head = g_mesh + g_play;   /* mat am day dau */
			}
		}
	}
}

static void run_ms(long ms)
{
	for (long i = 0; i < ms * (HEAD_TICK_HZ / 1000); i++)
	{
		tick();
		if (((i + 1) % (HEAD_TICK_HZ / 1000)) == 0) { g_ms++; HeadCore_Service(g_ms); }
	}
}

static int run_until_idle(void)
{
	HeadStatus st;
	for (long t = 0; t < 30000; t++)
	{
		run_ms(1);
		HeadCore_GetStatus(&st);
		if ((t > 2) && (st.state == HEAD_STATE_IDLE)) return 1;
	}
	return 0;
}

static double spc(void) { return HeadCore_StepsPerCdeg(HEAD_AXIS_PAN) * 100.0; }   /* xung / do */
static long deg_steps(double d) { return lround(d * spc()); }
static double real_deg(void) { return g_head / spc(); }
static double reported_deg(void) { HeadStatus st; HeadCore_GetStatus(&st); return st.pan_cdeg / 100.0; }

/* Xung cua mot vi buoc ~0.028 do; lam tron cdeg->xung lech toi 1 xung. */
#define TOL_DEG 0.06

static void reset_with_play(double play_deg)
{
	memset(g_port, 0, sizeof(g_port));
	memset(g_level, 0, sizeof(g_level));
	memset(g_edges, 0, sizeof(g_edges));
	g_ms = 0;
	HeadCore_Init(&PAN_PINS, &TILT_PINS);
	(void)HeadCore_Zero();
	g_play = deg_steps(play_deg);
	g_mesh = 0;
	g_head = 0;      /* nhu sau HOME: dau tua mat rang duong (doan cuoi HOME quay trai) */
}

static int go(double deg)
{
	(void)HeadCore_Command((int32_t)lround(deg * 100.0), 0);
	return run_until_idle();
}

static void test_reversal_turns_the_backlash_once(void)
{
	printf("test_reversal_turns_the_backlash_once\n");
	const double b = HEAD_PAN_BACKLASH_CDEG / 100.0;
	reset_with_play(b);
	long e0 = g_edges[0];
	CHECK(go(30.0), "+30 finishes");
	CHECK(g_edges[0] - e0 == deg_steps(30.0), "first move left (same side as HOME): no extra pulses");
	CHECK(fabs(real_deg() - 30.0) < TOL_DEG, "head really at +30");

	e0 = g_edges[0];
	CHECK(go(60.0), "+60 finishes");
	CHECK(g_edges[0] - e0 == deg_steps(60.0) - deg_steps(30.0), "same direction: no extra pulses");

	e0 = g_edges[0];
	CHECK(go(20.0), "+20 (turning back right) finishes");
	CHECK(g_edges[0] - e0 == (deg_steps(60.0) - deg_steps(20.0)) + g_play, "reversal: exactly the backlash extra");
	CHECK(fabs(real_deg() - 20.0) < TOL_DEG, "head really at +20, not short by the backlash");
	CHECK(fabs(reported_deg() - 20.0) < 0.011, "firmware reports the head angle +20");

	e0 = g_edges[0];
	CHECK(go(-45.0), "-45 (still right) finishes");
	CHECK(g_edges[0] - e0 == deg_steps(20.0) + deg_steps(45.0), "same direction right: no extra pulses");
	CHECK(fabs(real_deg() + 45.0) < TOL_DEG, "head really at -45");

	e0 = g_edges[0];
	CHECK(go(0.0), "back to 0 (left) finishes");
	CHECK(g_edges[0] - e0 == deg_steps(45.0) + g_play, "reversal back left: the backlash again");
	CHECK(fabs(real_deg()) < TOL_DEG && fabs(reported_deg()) < 0.011, "head really at 0 and reported 0");
}

static void test_poi_presets_land_on_the_set_angle(void)
{
	printf("test_poi_presets_land_on_the_set_angle\n");
	const double b = HEAD_PAN_BACKLASH_CDEG / 100.0;
	reset_with_play(b);
	static const double seq[] = { 90.0, -90.0, 45.0, 0.0, -160.0, 160.0, 12.5, 12.0, -0.5, 0.0 };
	double worst = 0.0;
	for (unsigned k = 0; k < sizeof(seq) / sizeof(seq[0]); k++)
	{
		(void)go(seq[k]);
		double err = fabs(real_deg() - seq[k]);
		if (err > worst) worst = err;
	}
	printf("       worst |real - set| = %.3f deg\n", worst);
	CHECK(worst < TOL_DEG, "FRONT/LEFT/RIGHT/ANGLE: the head stops on the set angle from either side");
	(void)go(170.0);
	CHECK(fabs(real_deg() - 160.0) < TOL_DEG, "a preset past the limit is held at 160");
	(void)go(-170.0);
	CHECK(fabs(real_deg() + 160.0) < TOL_DEG, "and -170 at -160: the head never goes past the soft limit");
}

static void test_taps_and_hold(void)
{
	printf("test_taps_and_hold\n");
	const double b = HEAD_PAN_BACKLASH_CDEG / 100.0;
	const double tap = 20.0 * 16.0 / spc();   /* nut web: 20 buoc du = 9 do */
	reset_with_play(b);
	for (int i = 0; i < 3; i++) { (void)HeadCore_Step(20, 0); (void)run_until_idle(); }
	CHECK(fabs(real_deg() - 3 * tap) < TOL_DEG, "3 taps left: 27 deg, no backlash added between same-side taps");
	long e0 = g_edges[0];
	(void)HeadCore_Step(-20, 0); (void)run_until_idle();
	CHECK(g_edges[0] - e0 == 320 + g_play && fabs(real_deg() - 2 * tap) < TOL_DEG,
	      "first tap right after left: one tap plus the backlash, head moves a full tap");
	e0 = g_edges[0];
	(void)HeadCore_Step(-20, 0); (void)run_until_idle();
	CHECK(g_edges[0] - e0 == 320, "second tap right: just the tap");

	for (int i = 0; i < 5; i++) { (void)HeadCore_Step(20, 0); run_ms(2); }   /* nhan don 5 lan */
	(void)run_until_idle();
	CHECK(fabs(real_deg() - 6 * tap) < TOL_DEG, "5 fast taps left while moving: 5 taps, backlash once");

	(void)go(0.0);
	for (int i = 0; i < 8; i++) { (void)HeadCore_Jog(-1, 0, g_ms); run_ms(100); }
	(void)HeadCore_Jog(0, 0, g_ms);
	(void)run_until_idle();
	CHECK(fabs(real_deg() - reported_deg()) < TOL_DEG, "hold right 0.8 s then release: reported angle is the real one");
	for (int i = 0; i < 8; i++) { (void)HeadCore_Jog(1, 0, g_ms); run_ms(100); }
	(void)HeadCore_Jog(0, 0, g_ms);
	(void)run_until_idle();
	CHECK(fabs(real_deg() - reported_deg()) < TOL_DEG, "then hold left: still the real one (backlash taken once)");
}

static void test_stop_mid_reversal(void)
{
	printf("test_stop_mid_reversal\n");
	const double b = HEAD_PAN_BACKLASH_CDEG / 100.0;
	reset_with_play(b);
	(void)go(40.0);
	(void)HeadCore_Command(-4000, 0);
	run_ms(30);                     /* van dang quay het khe ro */
	HeadCore_Halt();
	(void)run_until_idle();
	CHECK(fabs(real_deg() - reported_deg()) < TOL_DEG, "STOP inside the backlash: reported angle still the real one");
	(void)go(10.0);
	CHECK(fabs(real_deg() - 10.0) < TOL_DEG, "and the next command lands exactly");
	(void)go(25.0);
	CHECK(fabs(real_deg() - 25.0) < TOL_DEG, "from either side");
}

/* So ngau nhien co dinh: lap lai giong nhau moi lan chay. */
static uint32_t g_rng = 12345U;
static double rnd_deg(void)
{
	g_rng = g_rng * 1103515245U + 12345U;
	return ((double)((g_rng >> 8) % 32001U) - 16000.0) / 100.0;
}

static void test_never_drifts(void)
{
	printf("test_never_drifts\n");
	const double b = HEAD_PAN_BACKLASH_CDEG / 100.0;
	/* Bu dung khe ro that: chinh xac. */
	reset_with_play(b);
	double worst = 0.0;
	for (int k = 0; k < 60; k++)
	{
		double d = rnd_deg();
		(void)go(d);
		double err = fabs(real_deg() - d);
		if (err > worst) worst = err;
	}
	printf("       backlash set = real: worst %.3f deg after 60 random moves\n", worst);
	CHECK(worst < TOL_DEG, "60 random presets: every one lands exactly, nothing accumulates");

	/* Dat lech khe ro that (do sai 0.3 do): sai so giu trong muc lech, khong cong don. */
	reset_with_play(b - 0.3);
	worst = 0.0;
	for (int k = 0; k < 60; k++)
	{
		double d = rnd_deg();
		(void)go(d);
		double err = fabs(real_deg() - d);
		if (err > worst) worst = err;
	}
	printf("       backlash set 0.3 deg too large: worst %.3f deg after 60 random moves\n", worst);
	CHECK(worst < 0.3 + TOL_DEG, "a measurement 0.3 deg off: error stays within 0.3 deg, never grows");
}

int main(void)
{
	printf("HEAD_PAN_BACKLASH_CDEG = %d\n", HEAD_PAN_BACKLASH_CDEG);
	if (HEAD_PAN_BACKLASH_CDEG == 0)
	{
		printf("Bo qua: HEAD_PAN_BACKLASH_CDEG = 0 (build voi -DHEAD_PAN_BACKLASH_CDEG=150)\n");
		return 0;
	}
	test_reversal_turns_the_backlash_once();
	test_poi_presets_land_on_the_set_angle();
	test_taps_and_hold();
	test_stop_mid_reversal();
	test_never_drifts();
	if (g_fail != 0)
	{
		printf("\n%d TEST FAIL\n", g_fail);
		return 1;
	}
	printf("\nTAT CA TEST PASS\n");
	return 0;
}
