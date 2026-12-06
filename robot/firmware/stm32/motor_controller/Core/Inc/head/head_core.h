#ifndef HEAD_CORE_H
#define HEAD_CORE_H

/* Dau quay camera PAN/TILT: hai motor buoc qua driver DRV8825.
 *
 * Lop logic thuan (test duoc tren host: tests/test_head_core.c). Khong goi HAL;
 * chi ghi BSRR cua cac chan STEP/DIR/nEN mo ta trong HeadAxisPins.
 *
 * Mo hinh dieu khien: VI TRI. Host gui goc dich (centi-do), firmware tu chay
 * profile hinh thang (tang toc / toc do toi da / giam toc) va dung dung so
 * buoc. Tick HEAD_TICK_HZ do TIM6 goi (head.c), profile cap nhat moi
 * HEAD_PROFILE_DIV tick.
 *
 * KHONG CO CONG TAC HANH TRINH / ENCODER. Moc vi tri lay bang VAT CAN CO KHI
 * (HEAD,<seq>,HOME): moi truc quay cham ve phia vat can qua ca hanh trinh lon
 * nhat co the (HEAD_*_HOME_SEEK_CDEG); khi da ep vao vat can, motor buoc truot
 * buoc tai cho (tieng rung "te te" la binh thuong). Het quang seek, firmware
 * coi truc dang nam o vat can = +/-HEAD_*_HOME_OFFSET_CDEG roi chay ve 0 do.
 * Sau do vi tri la vong ho: dem so xung da phat. "Da toi dich" trong FB nghia
 * la "da phat du xung", khong phai da xac nhan bang cam bien. Tat driver
 * (OFF) lam motor tha troi nen mat moc -> phai HOME (hoac ZERO tay) lai.
 *
 * Sai so homing: khi ep vao vat can roi dung, roto nam o mot vi tri can bang
 * cach vat can toi da +/-2 buoc du. Vi tri do lap lai giong nhau neu quang
 * seek luon ket thuc o cung pha dien cua driver (HEAD_HOME_PHASE_ALIGN), nen
 * moc 0 lap lai moi lan HOME va chi can hieu chinh HOME_OFFSET mot lan.
 *
 * Thong so co khi duoi day theo phan cung 14/11/2026 (motor 17HD4401S,
 * DRV8825 vi buoc 1/16 ca hai truc (TILT tu 01/12, PAN tu 02/12/2026), PAN hop so 4:1, TILT hop so 16:1). Doi phan
 * cung thi sua cho khop.
 */

#include "main.h"
#include <stdint.h>

/* ---- Tan so ---------------------------------------------------------------- */
#ifndef HEAD_TICK_HZ
#define HEAD_TICK_HZ 10000U          /* TIM6 update, 100 us/tick */
#endif

#ifndef HEAD_PROFILE_DIV
#define HEAD_PROFILE_DIV 10U         /* profile cap nhat 1 kHz */
#endif

/* Xung STEP cao 1 tick (100 us) roi thap it nhat 1 tick -> tran HEAD_TICK_HZ/2.
 * DRV8825 can >= 1.9 us cao va >= 1.9 us thap, du thoai mai. */
#ifndef HEAD_MAX_STEP_HZ
#define HEAD_MAX_STEP_HZ 4000.0f
#endif

/* ---- Co khi (14/11/2026) ---------------------------------------------------
 * Ca hai truc: motor 17HD4401S (NEMA17 42x42, 1.8 do/buoc, 0.42 Nm).
 *   PAN : hop so hanh tinh 4:1 (vanh 42, mat troi 14, hanh tinh 14; 24/11/2026)
 *         -> 1 buoc du = 0.45 do tai truc ra.
 *   TILT: hop so 16:1 (24/11/2026) -> 1 buoc du = 0.1125 do tai truc ra. Dau +
 *         Meta Quest 3 (~2 kg, trong tam ~183 mm tren truc) can ~1.1 Nm o 18 do,
 *         tuc ~0.08 Nm o motor: con du nhieu. Luc ep vat can khi HOME lai lon
 *         (~6 Nm o 1.5 A). Thuc te voi Quest 3 dong TILT can ~1 A (Vref
 *         0.45-0.5 V, 01/12/2026): thap hon thi truot buoc khi ngua len.
 * Vi buoc rieng tung truc, phai khop chan M0-M2 cua TUNG DRV8825. Ca hai 1/16:
 *   PAN  1/16: M0 THAP, M1 THAP, M2 CAO (HEAD_PAN_MICROSTEP; 02/12/2026, truoc 1/4)
 *   TILT 1/16: M0 THAP, M1 THAP, M2 CAO (HEAD_TILT_MICROSTEP; 01/12/2026)
 * Vi buoc nho thi dong cuon day gan sin hon nen chay mem hon, nhat la khi
 * quay cham: PAN 1/4 o 5-10 do/s chi 44-89 xung/s, moi xung nhay 0.11 do nen
 * thay khung. PAN 1/16 = 35.6 xung/do: 60 do/s = 2133 xung/s, duoi tran
 * HEAD_MAX_STEP_HZ, nen PAN khong mat toc do nao. Doi cong tac
 * M0-M2 thi doi macro cua truc do cho khop (1 = buoc du, 2, 4, 8, 16, 32), neu
 * khong goc truc do sai dung ty le. TILT 1/16 = 142 xung/do, nen tran
 * HEAD_MAX_STEP_HZ 4000 gioi han TILT ~28 do/s (JOG 30 va lenh goc 60 deu bi
 * ha ve muc nay; HOME 20 do/s khong doi).
 * Vi buoc nho nhat tai truc ra: PAN 0.028 do, TILT 0.007 do. */
#ifndef HEAD_MOTOR_STEPS_PER_REV
#define HEAD_MOTOR_STEPS_PER_REV 200.0f   /* motor 1.8 do/buoc */
#endif

/* HEAD_MICROSTEP: mac dinh chung cua hai truc (build/test dat ca hai mot luc). */
#ifndef HEAD_MICROSTEP
#define HEAD_MICROSTEP 16.0f
#endif
#ifndef HEAD_PAN_MICROSTEP
#define HEAD_PAN_MICROSTEP HEAD_MICROSTEP  /* DRV8825 M0=0 M1=0 M2=1 -> 1/16 (02/12/2026, truoc 1/4) */
#endif
#ifndef HEAD_TILT_MICROSTEP
#define HEAD_TILT_MICROSTEP HEAD_MICROSTEP /* DRV8825 M0=0 M1=0 M2=1 -> 1/16 (01/12/2026) */
#endif

#ifndef HEAD_PAN_GEAR_RATIO
#define HEAD_PAN_GEAR_RATIO 4.0f          /* hop so hanh tinh 4:1 (vong motor / vong truc PAN, 24/11/2026) */
#endif

#ifndef HEAD_TILT_GEAR_RATIO
#define HEAD_TILT_GEAR_RATIO 16.0f        /* hop so 16:1 (24/11/2026) */
#endif

/* ---- Homing bang vat can co khi --------------------------------------------
 * HOME_DIR: chieu quay toi vat can (+1 = chieu duong: PAN quay trai, TILT
 * ngua len; -1 = chieu am: PAN quay phai, TILT cui xuong).
 * HOME_SEEK: quang quay toi vat can. Quay thua sau khi cham vat can chi la
 * truot buoc tai cho ("te te"), nhung cang it cang do mon va do rung.
 * HOME_OFFSET: khoang cach tu canh vat can ve 0 do (centi-do). Day la NUT
 * HIEU CHINH: HOME xong ma dau chua thang thi sua so nay (moc lap lai, xem
 * HEAD_HOME_PHASE_ALIGN).
 *
 * PAN (05/11/2026): vat can (khoi vang) o phia sau, canh phai cach 0 do 174
 * do ve ben phai. Homing quay PHAI 190 do toi vat can, roi quay TRAI 174 do
 * ve 0. Gia dinh canh trai cua vat can doi xung o 174 do ben trai.
 * CHU Y: 190 do chi du khi dau dang nam trong khoang [174 phai .. 16 trai].
 * Lech trai hon 16 do thi het quang seek ma chua cham vat can -> moc 0 sai.
 * stm32_bridge dua dau ve 0 truoc khi tat (head_park_on_shutdown) de lan
 * khoi dong sau nam trong khoang nay. Muon HOME duoc tu MOI vi tri thi dat
 * HEAD_PAN_HOME_SEEK_CDEG = 36000 (truot buoc lau hon).
 *
 * TILT (14/11/2026, hop so 16:1 tu 24/11/2026): vat can o phia CUI 20 do tai
 * truc ra. Homing cui xuong toi vat can roi ngua len 20 do ve thang (20 do =
 * 177.8 buoc du, lam tron toi vi buoc 0.028 do). SEEK 27 do (26/11/2026, truoc
 * la 44): cui toi da 27 do o 20 do/s. Xuat phat o 0 do thi cham vat can sau 20
 * do va chi truot buoc 7 do (truoc 24). CHU Y: chi cham duoc vat can khi dau
 * dang ngua khong qua 7 do (gioi han mem +18); ngua hon thi moc 0 lech len
 * dung phan thieu. Dau xuat phat o 0 sau head_park_on_shutdown.
 * KHU RO (02/12/2026): khi gan Quest 3, trong luc keo dau ve truoc (cui) tu
 * cui 20 do toi ngua ~4 do, nen dau luon tua HET khoang ro hop so ve phia
 * truoc, cung mot mat rang. Rieng luc HOME, motor ep dau vao vat can bang mat
 * rang kia; quay lai thi motor di het khoang ro (~2.5 do) truoc khi nhac dau,
 * nen dau gục xuong dung khoang ro. HEAD_TILT_HOME_OFFSET_CDEG = 20 do vat can
 * + 2.5 do ro = 2250: HOME xong dau THANG va van tua het ro ve truoc. Do bang
 * thuoc thuy sau HOME: con cui x do thi cong them 100*x; ngua thi tru. Ngua
 * qua ~8 do trong luc doi chieu, dau lat sang mat rang sau va cao hon goc
 * lenh dung khoang ro (xem docs/HEAD_PAN_TILT.md). Offset 22.5 do thi seek
 * 27 do chi cham vat can khi dau ngua khong qua 4.5 do. Qua hop so 16:1, luc ep vao vat can lon gap ~14 lan
 * luc motor: HEAD_HOME_SPEED_DPS giu cham va dong TILT nen dat thap (xem
 * docs/HEAD_PAN_TILT.md). */
#ifndef HEAD_PAN_HOME_DIR
#define HEAD_PAN_HOME_DIR (-1)
#endif
#ifndef HEAD_PAN_HOME_SEEK_CDEG
#define HEAD_PAN_HOME_SEEK_CDEG 19000
#endif
#ifndef HEAD_PAN_HOME_OFFSET_CDEG
#define HEAD_PAN_HOME_OFFSET_CDEG 17400
#endif

#ifndef HEAD_TILT_HOME_DIR
#define HEAD_TILT_HOME_DIR (-1)
#endif
#ifndef HEAD_TILT_HOME_SEEK_CDEG
#define HEAD_TILT_HOME_SEEK_CDEG 2700
#endif
#ifndef HEAD_TILT_HOME_OFFSET_CDEG
#define HEAD_TILT_HOME_OFFSET_CDEG 2250   /* 20 do vat can + 2.5 do ro hop so (02/12/2026) */
#endif

/* Toc do luc tim vat can (truc ra): cham de cham nhe va truot buoc em. */
#ifndef HEAD_HOME_SPEED_DPS
#define HEAD_HOME_SPEED_DPS 20.0f
#endif

/* Het quang seek: dung yen chung nay (driver van giu) cho roto het rung va
 * nam yen o vi tri can bang canh vat can, roi moi quay ve 0. */
#ifndef HEAD_HOME_SETTLE_MS
#define HEAD_HOME_SETTLE_MS 200U
#endif

/* = 1: keo dai quang seek them 0..(4*HEAD_MICROSTEP - 1) xung de no luon ket
 * thuc o cung pha dien cua bo dem buoc trong DRV8825 (chu ky 4 buoc du).
 * Roto bi ep vao vat can se nam o vi tri can bang cua pha do, nen moc 0 lap
 * lai giong nhau moi lan HOME (thay vi lech ngau nhien toi +/-2 buoc du).
 * Gia dinh: DRV8825 va STM32 cung duoc cap nguon (bo dem cua ca hai bat dau
 * tu 0). Chi reset STM32 (nap code, rut USB) ma driver van co nguon thi lan
 * HOME sau co the lech toi +/-2 buoc; tat/bat nguon ca robot de lap lai. */
#ifndef HEAD_HOME_PHASE_ALIGN
#define HEAD_HOME_PHASE_ALIGN 1
#endif

/* Gioi han goc tinh tu moc 0, centi-do. Phai NHO HON khoang cach toi vat can
 * de khong bao gio ep vao vat can khi chay binh thuong. Lenh goc tuyet doi
 * vuot gioi han (nhung trong +/-HEAD_ANGLE_MAX_CDEG) duoc KEP ve gioi han, dau van
 * quay toi do; STEP/JOG cung dung lai o gioi han (03/12/2026, truoc la tu choi). */
/* PAN: +/-160 do (03/12/2026, truoc 170), cach canh vat can (174 do) 14 do: du cho
 * sai so HOME, do ro hop so 4:1 va mot it truot buoc ma khong cham vat can. */
#ifndef HEAD_PAN_LIMIT_CDEG
#define HEAD_PAN_LIMIT_CDEG 16000
#endif

/* BU DO RO HOP SO PAN KHI DOI CHIEU (06/12/2026). Truc PAN dung thang dung, trong
 * luong dau khong ep banh rang ve phia nao: sau moi lan quay, banh rang nam yen o
 * mat rang vua day. Khi DOI CHIEU, motor phai quay het khe ro moi day duoc dau,
 * nen dau hut dung chung do. Firmware nho dau dang tua mat rang nao va moi lan
 * doi chieu thi quay them dung khe ro; di tiep cung chieu thi khong them gi.
 * Goc bao ve (FB pan_cdeg) la goc DAU, khong phai goc motor.
 * HOME ket thuc bang doan quay TRAI (tu vat can phai ve 0), nen sau HOME dau tua
 * mat rang quay trai va HEAD_PAN_HOME_OFFSET_CDEG giu nguyen.
 * 0 = tat (mac dinh: chua do). DO TRUOC KHI DAT: HOME, lenh PAN +5 do, roi lenh
 * giam dan 4.9, 4.8, ... do (moi lan 0.1 do); goc ma dau BAT DAU quay phai la G.
 * Do ro = (5 - G) do; dat HEAD_PAN_BACKLASH_CDEG = 100 * (5 - G). Lam 3 lan lay
 * trung binh. Xem docs/HEAD_PAN_TILT.md "Bu do ro PAN". */
#ifndef HEAD_PAN_BACKLASH_CDEG
#define HEAD_PAN_BACKLASH_CDEG 0
#endif
#if (HEAD_PAN_BACKLASH_CDEG < 0) || (HEAD_PAN_BACKLASH_CDEG > 500)
#error "HEAD_PAN_BACKLASH_CDEG phai trong 0..500 (0..5 do); lon hon nua thi do lai hoac sua hop so"
#endif
/* Dat bu lon hon do ro that thi moi lan doi chieu dau vuot dich dung phan du. Giu
 * khoang cach vat can: gioi han mem + bu + 1 do sai so HOME phai < canh vat can. */
#if (HEAD_PAN_LIMIT_CDEG + HEAD_PAN_BACKLASH_CDEG + 100) >= HEAD_PAN_HOME_OFFSET_CDEG
#error "HEAD_PAN_LIMIT_CDEG + HEAD_PAN_BACKLASH_CDEG + 1 do phai nho hon HEAD_PAN_HOME_OFFSET_CDEG"
#endif
/* Lenh goc ngoai +/-180 do la vo nghia: ERR,head_limit thay vi kep. */
#ifndef HEAD_ANGLE_MAX_CDEG
#define HEAD_ANGLE_MAX_CDEG 18000
#endif

/* TILT: +/-18 do (cui 18, ngua 18) = 160 buoc du qua hop so 16:1; vat can cui
 * o 20 do. Sai so homing (+/-2 buoc du = +/-0.23 do, cong do ro hop so) van
 * con cach vat can > 1 do. Phia ngua khong co vat can trong firmware; neu co vat
 * can co khi phia tren thi no phai xa hon 18 do. */
#ifndef HEAD_TILT_LIMIT_CDEG
#define HEAD_TILT_LIMIT_CDEG 1800
#endif

/* TILT luon KET THUC bang mot doan DI LEN (03/12/2026). Khi cui xuong, ma sat
 * truc co the giu dau lai tren mat rang "dap xuong" thay vi de trong luc keo no
 * ve mat rang "nang len"; luc di len motor phai chay het khoang ro (~2.5 do)
 * moi nhac duoc dau, nen dau thap hon goc lenh. Vi vay moi lan TILT dung lai sau
 * khi di xuong (lenh goc, STEP, nha JOG), firmware cui them doan nay roi di len
 * lai dung doan nay: dau luon tua mat rang nang len, dung goc nhu sau HOME (HOME
 * cung ket thuc bang doan di len). Di len thi khong lam gi them. 0 = tat. */
#ifndef HEAD_TILT_APPROACH_CDEG
#define HEAD_TILT_APPROACH_CDEG 250
#endif
#if (HEAD_TILT_HOME_DIR >= 0) || (HEAD_TILT_APPROACH_CDEG < 0)
#error "HEAD_TILT_APPROACH_CDEG gia dinh vat can TILT o phia cui (HEAD_TILT_HOME_DIR < 0) va >= 0"
#endif

#if (HEAD_PAN_LIMIT_CDEG >= HEAD_PAN_HOME_OFFSET_CDEG) || (HEAD_TILT_LIMIT_CDEG >= HEAD_TILT_HOME_OFFSET_CDEG)
#error "HEAD_*_LIMIT_CDEG phai nho hon HEAD_*_HOME_OFFSET_CDEG (khong duoc cham vat can)"
#endif
#if (HEAD_PAN_HOME_SEEK_CDEG <= HEAD_PAN_HOME_OFFSET_CDEG) || (HEAD_TILT_HOME_SEEK_CDEG <= HEAD_TILT_HOME_OFFSET_CDEG)
#error "HEAD_*_HOME_SEEK_CDEG phai lon hon HEAD_*_HOME_OFFSET_CDEG"
#endif

/* ---- Nut bam (STEP / JOG) ------------------------------------------------------
 * Nhan 1 lan: HEAD,<seq>,STEP,<n_pan>,<n_tilt> quay n BUOC DU cua motor
 * (1 buoc du = HEAD_PAN_/TILT_MICROSTEP vi buoc; tai truc ra: PAN 1.8/4 = 0.45 do,
 * TILT 1.8/16 = 0.1125 do).
 * Giu nut: HEAD,<seq>,JOG,<dir_pan>,<dir_tilt> (dir -1/0/1) quay lien tuc;
 * host phai gui lai it nhat moi HEAD_JOG_TIMEOUT_MS, im lang qua han thi
 * firmware tu giam toc dung (deadman: mat mang khong lam dau quay chay mai). */
#ifndef HEAD_JOG_SPEED_DPS
#define HEAD_JOG_SPEED_DPS 30.0f
#endif
#ifndef HEAD_JOG_TIMEOUT_MS
#define HEAD_JOG_TIMEOUT_MS 300U
#endif

/* Toc do / gia toc tai truc ra (do/s, do/s^2). */
#ifndef HEAD_MAX_SPEED_DPS
#define HEAD_MAX_SPEED_DPS 60.0f
#endif

#ifndef HEAD_ACCEL_DPS2
#define HEAD_ACCEL_DPS2 120.0f
#endif

/* Dao chieu DIR neu motor quay nguoc quy uoc:
 *   PAN  duong = quay trai (nhin tu tren xuong, nguoc chieu kim dong ho, REP-103)
 *   TILT duong = ngua len
 * Kiem tra truoc khi HOME lan dau: ZERO roi STEP +1 PAN phai quay TRAI,
 * STEP +1 TILT phai NGUA len; sai thi dat *_DIR_INVERT = 1U. */
#ifndef HEAD_PAN_DIR_INVERT
#define HEAD_PAN_DIR_INVERT 0U
#endif

#ifndef HEAD_TILT_DIR_INVERT
#define HEAD_TILT_DIR_INVERT 0U
#endif

/* ---- Kieu du lieu ------------------------------------------------------------ */
#define HEAD_AXIS_PAN  0U
#define HEAD_AXIS_TILT 1U
#define HEAD_AXIS_COUNT 2U

typedef struct
{
	GPIO_TypeDef *step_port;
	uint16_t step_pin;
	GPIO_TypeDef *dir_port;
	uint16_t dir_pin;
	uint8_t dir_invert;
	GPIO_TypeDef *en_port;   /* nEN cua DRV8825, tich cuc MUC THAP */
	uint16_t en_pin;
} HeadAxisPins;

typedef enum
{
	HEAD_OK = 0,
	HEAD_ERR_NOT_ZEROED,     /* chua ZERO (hoac da OFF) -> khong co moc vi tri */
	HEAD_ERR_LIMIT,          /* goc dich ngoai gioi han */
	HEAD_ERR_BUSY            /* dang HOME, hoac ZERO/HOME khi dang chay */
} HeadResult;

typedef enum
{
	HEAD_STATE_OFF = 0,      /* driver tat (nEN cao), khong giu luc, khong co moc */
	HEAD_STATE_IDLE = 1,     /* driver bat, co moc, ca hai truc da phat du xung toi dich */
	HEAD_STATE_MOVING = 2,
	HEAD_STATE_HOMING = 3,   /* dang tim vat can / cho on dinh / chay ve 0 */
	HEAD_STATE_NO_REF = 4    /* driver bat (giu luc) nhung KHONG co moc: HOME bi STOP giua chung */
} HeadState;

typedef struct
{
	HeadState state;
	uint8_t zeroed;
	int32_t pan_cdeg;        /* vi tri hien tai (tu so xung), centi-do */
	int32_t tilt_cdeg;
} HeadStatus;

/* ---- API ------------------------------------------------------------------- */
/* Khoi tao: copy chan, nEN cao (tat), STEP thap, DIR theo chieu duong. */
void HeadCore_Init(const HeadAxisPins *pan, const HeadAxisPins *tilt);

/* Dat goc dich (centi-do, tuyet doi tu moc ZERO) cho ca hai truc. */
HeadResult HeadCore_Command(int32_t pan_cdeg, int32_t tilt_cdeg);

/* Vi tri hien tai = 0 cho ca hai truc, bat driver de giu luc.
 * Cach du phong: nguoi van hanh tu can dau ve huong FRONT/thang bang. */
HeadResult HeadCore_Zero(void);

/* Bat driver, tim vat can roi chay ve 0 (ca hai truc song song).
 * Tien trinh do HeadCore_Service() day; xong thi state = IDLE, co moc. */
HeadResult HeadCore_Home(void);

/* Nhan nut: dich chuyen tuong doi n buoc du (co dau), cong don vao dich hien
 * tai, chan o gioi han. Can co moc. */
HeadResult HeadCore_Step(int32_t pan_full_steps, int32_t tilt_full_steps);

/* Giu nut: dir -1/0/1 moi truc. Truc co dir != 0 chay ve gioi han o toc do
 * JOG; dir = 0 giam toc dung. Moi lan goi gia han deadman. Can co moc. */
HeadResult HeadCore_Jog(int8_t pan_dir, int8_t tilt_dir, uint32_t now_ms);

/* Goi moi vong main loop: chuyen pha homing, het han deadman JOG. */
void HeadCore_Service(uint32_t now_ms);

/* Tat driver ngay (nEN cao), dung phat xung, mat moc. */
void HeadCore_Off(void);

/* Giam toc ve 0 roi dung (giu driver bat). Dung cho lenh STOP.
 * Giu moc, TRU khi dang HOME: homing bi huy va state = NO_REF. */
void HeadCore_Halt(void);

void HeadCore_GetStatus(HeadStatus *status);

/* Truy van theo truc (test / chan doan). */
int32_t HeadCore_GetPositionSteps(uint8_t axis);
int32_t HeadCore_GetTargetSteps(uint8_t axis);
/* Goc DAU (xung) sau khi tinh khe ro; truc khong bu thi bang vi tri motor. */
int32_t HeadCore_GetHeadSteps(uint8_t axis);
uint8_t HeadCore_IsMoving(uint8_t axis);
float   HeadCore_StepsPerCdeg(uint8_t axis);

/* Goi tu TIM6 ISR (head.c), moi tick HEAD_TICK_HZ. */
void HeadCore_HandleTick(void);

#endif
