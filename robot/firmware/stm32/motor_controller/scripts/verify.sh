#!/usr/bin/env bash
# Verify nhanh phan logic thuan cua firmware (khong can toolchain ARM).
# Exit 0 = pass.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

echo "== build test host =="
for t in test_bno08x_parse test_usb_rx_queue; do
    gcc -std=c11 -Wall -Wextra -Werror -O1 \
        -I "$root/Core/Inc" \
        "$root/tests/$t.c" \
        -lm -o "$out/$t"
done

# motor_core.c chay voi main.h gia (tests/stubs) va -O0 nhu build Debug cua
# CubeIDE; #pragma optimize trong file van ap dung nhu tren MCU.
gcc -std=c11 -Wall -Wextra -Werror -O1 \
    -I "$root/Core/Inc" \
    "$root/tests/test_bno08x_rearm.c" "$root/Core/Src/imu/bno08x_rearm.c" \
    -o "$out/test_bno08x_rearm"

gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_motor_core.c" "$root/Core/Src/motor/motor_core.c" \
    -lm -o "$out/test_motor_core"

gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_usb_protocol.c" "$root/Core/Src/usb_protocol.c" \
    "$root/Core/Src/head/head_core.c" "$root/Core/Src/motor/motor_alarm_core.c" \
    "$root/Core/Src/motor/motor_encoder_core.c" \
    -lm -o "$out/test_usb_protocol"

# Encoder TIM3 + TIM1 (PCB V2) / TIM8 (chi giam sat): noi 16 -> 32 bit, toc do, TERR. Mo phong
# CNT, khong phai bang chung phan cung.
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_motor_encoder_core.c" "$root/Core/Src/motor/motor_encoder_core.c" \
    -o "$out/test_motor_encoder_core"

# ALM HBS57H (chi giam sat): bo loc, ca hai cuc tinh. Mo phong, khong phai
# bang chung phan cung.
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_motor_alarm_core.c" "$root/Core/Src/motor/motor_alarm_core.c" \
    -o "$out/test_motor_alarm_core"
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -DMOTOR_ALARM_ACTIVE_LEVEL=1U \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_motor_alarm_core.c" "$root/Core/Src/motor/motor_alarm_core.c" \
    -o "$out/test_motor_alarm_core_active_high"

# Dau quay PAN/TILT: thong so mac dinh, va mot ban toc do cao de cham tran
# HEAD_MAX_STEP_HZ (kiem tra do rong xung va khong mat xung o tran).
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_head_core.c" "$root/Core/Src/head/head_core.c" \
    -lm -o "$out/test_head_core"
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -DHEAD_MAX_SPEED_DPS=3000.0f -DHEAD_ACCEL_DPS2=30000.0f \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_head_core.c" "$root/Core/Src/head/head_core.c" \
    -lm -o "$out/test_head_core_fast"
# Ban ca hai truc vi buoc 1/4 nhu truoc 01/12/2026.
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -DHEAD_MICROSTEP=4.0f \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_head_core.c" "$root/Core/Src/head/head_core.c" \
    -lm -o "$out/test_head_core_micro4"
# Ban PAN van 1/4 (01-02/12/2026: cong tac PAN chua gat sang 1/16).
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -DHEAD_PAN_MICROSTEP=4.0f \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_head_core.c" "$root/Core/Src/head/head_core.c" \
    -lm -o "$out/test_head_core_pan4"
# Khu ro TILT kieu cu (03/12/2026): cui them roi len lai sau moi lan di xuong.
gcc -std=gnu11 -Wall -Wextra -Werror -O0 \
    -DHEAD_TILT_APPROACH_DIR=-1 \
    -I "$root/tests/stubs" -I "$root/Core/Inc" \
    "$root/tests/test_head_core.c" "$root/Core/Src/head/head_core.c" \
    -lm -o "$out/test_head_core_dir_down"

echo "== run =="
for t in test_bno08x_parse test_bno08x_rearm test_usb_rx_queue test_motor_core test_usb_protocol test_motor_alarm_core test_motor_alarm_core_active_high test_motor_encoder_core test_head_core test_head_core_fast test_head_core_micro4 test_head_core_pan4 test_head_core_dir_down; do
    echo "-- $t"
    "$out/$t"
done
