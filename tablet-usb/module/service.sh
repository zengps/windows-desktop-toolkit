#!/system/bin/sh
# Magisk late_start service stage. The daemon is detached before it can issue
# a USB function change, so losing this ADB transport cannot kill recovery.
MODDIR=${0%/*}
/system/bin/sh "$MODDIR/usbnet.sh" start
