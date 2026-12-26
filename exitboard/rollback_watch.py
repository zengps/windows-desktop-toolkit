"""One detached guard per private publication. No draft access, network probes or bridge changes."""
import argparse
import os
import time

import pool_manager as pm


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--trial", required=True)
    trial_id = parser.parse_args().trial
    record = pm._trial_record()
    if not record or record["id"] != trial_id or record["phase"] != "preparing":
        return 2
    (pm._trial_dir(trial_id) / "watcher-ready").write_text(str(os.getpid()), encoding="ascii")
    # The publisher holds the process lock from before arming through activation.
    # Acquiring it while still preparing means the publisher exited mid-switch.
    while True:
        record = pm._trial_record()
        if not record or record["id"] != trial_id or not pm._trial_active(record):
            return 0
        if record["phase"] == "pending":
            left = record["deadline"] - time.time()
            if left > 0:
                time.sleep(min(.5, left))
                continue
        if record.get("attempts", 0) >= pm._TRIAL_ATTEMPTS:
            return 1
        result = pm.rollback_trial(trial_id, automatic=True)
        if result["ok"]:
            return 0
        time.sleep(2 if result.get("trial", {}).get("phase") == "rollback_failed" else .25)


if __name__ == "__main__":
    raise SystemExit(main())
