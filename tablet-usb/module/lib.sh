#!/system/bin/sh
# Helpers for usbnet.sh, which sources this file; the design notes are there.
export PATH=/system/bin:/system/xbin:/vendor/bin
LIVE=/data/adb/modules/usbnet_eth           # Magisk writes disable/remove here
STAGED=/data/adb/modules_update/usbnet_eth  # installed, moved to LIVE at boot
STATE=/data/adb/usbnet_eth                  # root only: log, pid, queue, budget
PUBDIR=/dev/usbnet_eth                      # status readable from adb shell
PAUSE=$STATE/pause
G=/config/usb_gadget/g1
C=$G/configs/b.1
# CDC-NCM, not RNDIS: Windows starts its inbox UsbNcm driver for a member
# appended after MTP, while an appended RNDIS member stays at Code 10 (10-11).
NET=$G/functions/ncm.0
LINK=$C/f3
FN=$NET/ifname
# u_ether's default qmult=5 multiplies the request queue at high speed. On this
# host that queue wedged after the PC rebooted (11-02): backlog grew, tx_bytes
# froze, no frame left the gadget, and a UDC rebind did not clear it. qmult=1
# cleared it immediately and sustains normal throughput. configfs accepts the
# value only while the function is not linked into a bound config.
QMULT=1
PREFS=/data/system_de/0/UsbDeviceManagerPrefs.xml
BOOT=$(cat /proc/sys/kernel/random/boot_id 2>/dev/null)
PIDV=$$
mkdir -p $STATE && chmod 700 $STATE

log() {
    [ "$(stat -c %s $STATE/log 2>/dev/null || echo 0)" -gt 65536 ] && mv -f $STATE/log $STATE/log.old
    echo "$(date '+%m-%d %H:%M:%S') $*" >> $STATE/log
}

# /dev is a root-owned tmpfs: the adb shell can read this directory but cannot
# rename or replace it, and it is empty again after every reboot. The
# shell_data_file label is what lets the unprivileged shell read it (verified
# 10-11). Written only when the line changes.
LAST=""
publish() {
    line="state=$1 if=${2:-none} addr=${3:-none} usb=$(getprop sys.usb.state) mtp=$(file_transfer && echo 1 || echo 0) net=$(has_overlay && echo 1 || echo 0) pid=$PIDV boot=$BOOT"
    [ "$line" = "$LAST" ] && return
    LAST=$line
    if [ ! -d $PUBDIR ]; then
        mkdir -m 755 $PUBDIR && chcon u:object_r:shell_data_file:s0 $PUBDIR || return
    fi
    echo "$line" > $PUBDIR/.status && chmod 644 $PUBDIR/.status \
        && chcon u:object_r:shell_data_file:s0 $PUBDIR/.status && mv -f $PUBDIR/.status $PUBDIR/status
}

gadget_if() {
    n=$(cat $FN 2>/dev/null)
    case $n in ''|*%d*|*unnamed*) ;; *) echo "$n" ;; esac
}
addr_of() { [ -n "$1" ] && ip -4 -o addr show dev $1 2>/dev/null | awk '{print $4}' | head -n 1; }

# configfs takes a name template only while the netdev is unregistered. The
# NCM netdev registers at its first bind, which only this module performs.
name_gadget() {
    case $(cat $FN 2>/dev/null) in
        eth%d) ;;
        *unnamed*|*%d*) echo 'eth%d' > $FN 2>/dev/null && log "network member name template eth%d set" ;;
    esac
}
# EthernetTracker accepts only eth\d: first free name for a misnamed member.
free_eth() {
    n=0; while [ -e /sys/class/net/eth$n ]; do n=$((n + 1)); done; echo eth$n
}

# At most 3 automatic USB changes per 10 minutes, kept on disk so a restarted
# daemon cannot turn a host that never answers into a re-enumeration loop.
budget() {
    now=$(date +%s); keep=""; n=0
    for t in $(cat $STATE/cycles 2>/dev/null); do
        [ $((now - t)) -lt 600 ] && { keep="$keep $t"; n=$((n + 1)); }
    done
    [ $n -ge 3 ] && { log "USB change skipped: 3 in the last 10 minutes"; return 1; }
    echo "$keep $now" > $STATE/cycles
}

# Android owns f1=MTP and f2=ADB. f3 is deliberately within init's cleanup
# range: changing USB mode removes our addition, rather than leaking the
# network member into charging, PTP, MIDI, accessory or diagnostic modes.
file_transfer() { case $(getprop sys.usb.state) in mtp|mtp,*) return 0 ;; esac; return 1; }
# Only mtp,adb: its PID (0x2765) keeps the Windows adapter identity, and with
# it the ICS binding, stable. File transfer without debugging is left alone.
mtp_ready() {
    [ "$(getprop sys.usb.state)" = mtp,adb ] || return 1
    [ "$(getprop sys.usb.config)" = mtp,adb ] || return 1
    [ "$(readlink -f $C/f1)" = "$G/functions/ffs.mtp" ] || return 1
    [ "$(readlink -f $C/f2)" = "$G/functions/ffs.adb" ]
}
has_overlay() { [ "$(readlink -f $LINK)" = "$NET" ]; }

# Rebinding is what keeps MTP and ADB alive after our own unbind, so it gets
# a short retry instead of leaving the cable dark until the next replug.
rebind() {
    i=0
    while [ $i -lt 3 ]; do
        echo "$1" > $G/UDC 2>/dev/null && return 0
        sleep 1; i=$((i + 1))
    done
    log "could not rebind $1; Android rebinds on the next mode change or replug"
    return 1
}

# Only add a function after the host has already configured real MTP. Never
# replace Android's mode, PID, descriptors, MTP link or ADB link.
attach_network() {
    mtp_ready || return 1
    has_overlay && return 0
    [ ! -e $LINK ] && [ ! -L $LINK ] || { log "f3 is occupied; leaving it untouched"; return 1; }
    controller=$(cat $G/UDC)
    [ -n "$controller" ] && [ "$controller" != none ] || return 1
    [ "$(cat /sys/class/android_usb/android0/state 2>/dev/null)" = CONFIGURED ] || return 1
    name_gadget
    cur=$(gadget_if)
    case $cur in
        usb*|rndis*|ncm*)
            t=$(free_eth)
            ip link set dev "$cur" down && ip link set dev "$cur" name "$t" && ip link set dev "$t" up || return 1
            log "network member renamed $cur to $t" ;;
        eth*|'') ;;
        *) return 1 ;;
    esac
    budget || return 1
    before=$(getprop sys.usb.config)
    echo '' > $G/UDC || return 1
    # A framework mode change can race the unbind: then init owns the binding.
    if [ "$(getprop sys.usb.config)" != "$before" ] || [ -n "$(cat $G/UDC)" ]; then return 1; fi
    if [ "$(cat $NET/qmult 2>/dev/null)" != "$QMULT" ]; then
        echo "$QMULT" > $NET/qmult 2>/dev/null && log "network member qmult set to $QMULT" \
            || log "qmult stays at $(cat $NET/qmult 2>/dev/null): write refused"
    fi
    if ! mtp_ready || ! ln -s "$NET" "$LINK"; then
        rebind "$controller"
        return 1
    fi
    if ! echo "$controller" > $G/UDC; then
        has_overlay && rm "$LINK"
        rebind "$controller"
        log "network bind failed; restored MTP/ADB without the network member"
        return 1
    fi
    log "NCM network member appended to File transfer; Android's USB mode unchanged"
}

detach_network() {
    has_overlay || return 0
    controller=$(cat $G/UDC)
    before=$(getprop sys.usb.config)
    if [ -n "$controller" ] && [ "$controller" != none ]; then
        echo '' > $G/UDC || return 1
    fi
    has_overlay && rm "$LINK"
    if [ -n "$controller" ] && [ "$controller" != none ] \
        && [ "$(getprop sys.usb.config)" = "$before" ] && [ -z "$(cat $G/UDC)" ]; then
        rebind "$controller" || return 1
    fi
    log "network member removed; Android's USB mode and other functions preserved"
}

# Explicit repair only. Automatic TX recovery must not interrupt MTP copies
# or debugging by repeatedly re-enumerating the entire composite device.
cycle() {
    mtp_ready || { log "repair skipped: choose File transfer first"; return 1; }
    detach_network || return 1
    sleep 2
    attach_network
}

pref() { sed -n 's/.*"usb-screen-unlocked-config-0">\([^<]*\)<.*/\1/p' $PREFS 2>/dev/null; }
# Once per install: v1 left rndis (or an empty set) as the persisted default.
# File transfer becomes the default; later choices in Settings are the user's.
migrate_pref() {
    [ -e $STATE/mtp-migrated ] && return
    case $(pref) in
        rndis|'')
            svc usb setScreenUnlockedFunctions mtp
            [ "$(pref)" = mtp ] || return 1
            log "default USB mode set to File transfer" ;;
    esac
    touch $STATE/mtp-migrated
}

# Requests from the PC are human actions, so they reset the automatic budget.
# A repair rebuilds the member when it has no address, when TX is stalled, or
# when it was bound with a qmult other than ours (install over an older
# version: the value only changes on a fresh attach).
handle_request() {
    [ -e $STATE/req ] || return
    r=$(cat $STATE/req); rm -f $STATE/req
    log "request: $r"
    case $r in
        pause) touch $PAUSE; detach_network ;;
        repair) rm -f $PAUSE $STATE/cycles; next=0
            if mtp_ready && has_overlay && { [ -z "$(addr_of "$(gadget_if)")" ] || [ "${stuck:-0}" -ge 3 ] \
                || [ "$(cat $NET/qmult 2>/dev/null)" != "$QMULT" ]; }; then cycle; fi ;;
        cycle) rm -f $STATE/cycles; cycle ;;
    esac
}

running() {
    p=$(cat $STATE/pid 2>/dev/null)
    [ -n "$p" ] && grep -q usbnet /proc/$p/cmdline 2>/dev/null
}
stop() {
    running && kill "$(cat $STATE/pid)"
    i=0; while running && [ $i -lt 25 ]; do sleep 1; i=$((i + 1)); done
    running && { log "daemon did not stop"; return 1; }
    rm -rf $STATE/lock $STATE/pid
}
# USB function changes drop the adb session, so that work never runs in it.
detach() { nohup setsid /system/bin/sh $SELF "$@" > /dev/null 2>&1 < /dev/null & }
queue() {
    echo $1 > $STATE/req.new && mv -f $STATE/req.new $STATE/req
    running || detach daemon
}
