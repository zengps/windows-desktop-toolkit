#!/system/bin/sh
# Magisk removes the module at boot, so the configfs overlay is already gone.
# File transfer is the user's preference; do not clear or replace it.
rm -rf /data/adb/usbnet_eth /dev/usbnet_eth
