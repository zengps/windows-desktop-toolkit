#!/system/bin/sh
# usbnet_eth: the PC's internet over the USB cable while Android keeps File
# transfer and USB debugging. Android owns the USB mode and its f1/f2 links;
# in File transfer + debugging (mtp,adb) we append only f3 = CDC-NCM, which
# Windows drives with its inbox UsbNcm driver (an appended RNDIS member stays
# at Code 10). Choosing another mode lets init remove f3; we never force it.
# No automatic full-device re-enumeration for TX stalls: that would abort
# file copies and debugger sessions. Explicit repair rebuilds the member.
# The v1 rndis-only default is migrated once to File transfer; after that the
# USB preference is the user's. Disable/removal drops only our member.
# Commands: start | restart | stop | repair | pause | cycle | remove
# State: /dev/usbnet_eth/status (adb-readable), /data/adb/usbnet_eth/log (root).
SELF=$0
. ${0%/*}/lib.sh

# A stop waits until any current configfs transaction has rebound the gadget.
daemon() {
    if ! mkdir $STATE/lock 2>/dev/null; then
        running && exit 0
        rm -rf $STATE/lock; mkdir $STATE/lock 2>/dev/null || exit 0
    fi
    echo $$ > $STATE/pid
    QUIT=""
    trap 'rm -rf $STATE/lock $STATE/pid' EXIT
    trap 'QUIT=1' TERM INT
    log "daemon start pid $$ ($(grep '^version=' ${SELF%/*}/module.prop 2>/dev/null)) from ${SELF%/*}"
    [ -x /system/bin/tc ] || log "tc missing: TX stall detection is off"
    name_gadget
    until [ "$(getprop sys.boot_completed)" = 1 ]; do sleep 2; done
    migrate_pref
    next=0; prev_tx=""; stuck=0
    while true; do
        [ -n "$QUIT" ] && { log "daemon stop"; exit 0; }
        if [ -e $LIVE/disable ] || [ -e $LIVE/remove ]; then
            if detach_network; then
                PIDV=none; publish off
                log "module switched off; File transfer and other USB functions retained"; exit 0
            fi
            publish error; sleep 2; continue
        fi
        handle_request
        vbus=$(cat /sys/class/power_supply/usb/online 2>/dev/null)
        if [ "$vbus" != 1 ]; then
            [ -e $PAUSE ] && { rm -f $PAUSE; log "cable unplugged: pause ended"; }
            next=0
        fi
        if [ -e $PAUSE ]; then
            detach_network
            stuck=0; prev_tx=""
            publish paused "$(gadget_if)"
        elif ! mtp_ready; then
            # Init normally removes f3 itself. This is only owned-link cleanup
            # if a different USB configuration left it behind.
            detach_network
            stuck=0; prev_tx=""; next=0
            publish manual "$(gadget_if)"
        else
            if ! has_overlay && [ "$vbus" = 1 ] && [ "$(date +%s)" -ge $next ]; then
                if attach_network; then next=0; else next=$(( $(date +%s) + 60 )); fi
            fi
            ifc=$(gadget_if)
            if has_overlay && [ -n "$ifc" ] && [ "$(cat /sys/class/net/$ifc/carrier 2>/dev/null)" = 1 ]; then
                tx=$(cat /sys/class/net/$ifc/statistics/tx_bytes)
                bl=$(tc -s qdisc show dev $ifc 2>/dev/null | sed -n 's/.*backlog [^ ]* \([0-9]*\)p.*/\1/p' | head -n 1)
                if [ "${bl:-0}" -gt 0 ] && [ "$tx" = "$prev_tx" ]; then stuck=$((stuck + 1)); else stuck=0; fi
                prev_tx=$tx
                if [ $stuck -ge 3 ]; then
                    [ $stuck = 3 ] && log "TX stalled on $ifc; explicit repair required to avoid interrupting MTP/ADB"
                    publish stalled "$ifc" "$(addr_of "$ifc")"
                else
                    publish up "$ifc" "$(addr_of "$ifc")"
                fi
            else
                stuck=0; prev_tx=""
                publish idle "$ifc"
            fi
        fi
        w=0; while [ $w -lt 5 ] && [ ! -e $STATE/req ] && [ -z "$QUIT" ]; do sleep 2; w=$((w + 1)); done
    done
}

case $1 in
    daemon) daemon ;;
    start) running || detach daemon ;;
    restart) stop && detach daemon ;;
    stop) stop ;;
    repair|pause|cycle) queue $1 ;;
    remove) detach do-remove ;;
    do-remove)
        # Magisk applies modules_update before it honours "remove", so a module
        # still waiting for its first reboot loses the staged copy here.
        mkdir -p $LIVE && touch $LIVE/remove
        w=0; while running && [ $w -lt 20 ]; do sleep 1; w=$((w + 1)); done
        stop
        n=0; until detach_network; do
            n=$((n + 1)); [ $n -ge 3 ] && { PIDV=none; publish error; exit 1; }
            sleep 2
        done
        [ -f $STAGED/uninstall.sh ] && cp -f $STAGED/uninstall.sh $LIVE/uninstall.sh
        rm -rf $STAGED
        PIDV=none; publish off
        log "module marked for removal; Magisk deletes it at the next reboot" ;;
    *) echo "usage: $SELF start | restart | stop | repair | pause | cycle | remove"; exit 2 ;;
esac
