import glob
import os


_VENDOR_DRIVERS = {
    "0x1002": "radeonsi",  # AMD
    "0x8086": "iHD",       # Intel
}


def find_render_nodes() -> list[str]:
    nodes = sorted(glob.glob("/dev/dri/renderD*"))
    return [p for p in nodes if os.access(p, os.R_OK | os.W_OK)]


def detect_va_driver(node_path: str) -> str:
    name = os.path.basename(node_path)
    vendor_file = f"/sys/class/drm/{name}/device/vendor"
    try:
        with open(vendor_file, "r", encoding="utf-8") as f:
            vendor = f.read().strip().lower()
        return _VENDOR_DRIVERS.get(vendor, "")
    except OSError:
        return ""


def build_browser_gpu_args(use_weston: bool, env: dict[str, str]) -> list[str]:
    args: list[str] = ["--ozone-platform=wayland"] if use_weston else []
    if env.get("HOME_KP_CHROME_VAAPI") == "0":
        return args
    nodes = find_render_nodes()
    if not nodes:
        env["HOME_KP_CHROME_VAAPI"] = "0"
        return args
    if env.get("HOME_KP_CHROME_VAAPI") != "1":
        return args
    cur_driver = (env.get("LIBVA_DRIVER_NAME") or "").strip()
    if not cur_driver or cur_driver.lower() == "auto":
        detected = detect_va_driver(nodes[0])
        if detected:
            env["LIBVA_DRIVER_NAME"] = detected
        else:
            env.pop("LIBVA_DRIVER_NAME", None)
    args.extend([
        "--enable-features=VaapiVideoDecoder,VaapiVideoDecodeLinuxGL,VaapiIgnoreDriverChecks",
        "--ignore-gpu-blocklist",
    ])
    return args
