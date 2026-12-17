import tempfile
import unittest
from unittest import mock

import gpu_detect


class GpuDetectTest(unittest.TestCase):
    def test_no_render_node_falls_back_to_cpu(self):
        env = {"HOME_KP_CHROME_VAAPI": "1", "LIBVA_DRIVER_NAME": "radeonsi"}
        with mock.patch.object(gpu_detect, "find_render_nodes", return_value=[]):
            args = gpu_detect.build_browser_gpu_args(True, env)
        self.assertEqual(args, ["--ozone-platform=wayland"])
        self.assertEqual(env["HOME_KP_CHROME_VAAPI"], "0")

    def test_auto_driver_amd_and_intel(self):
        env = {"HOME_KP_CHROME_VAAPI": "1", "LIBVA_DRIVER_NAME": "auto"}
        with mock.patch.object(gpu_detect, "find_render_nodes", return_value=["/dev/dri/renderD128"]), \
             mock.patch.object(gpu_detect, "detect_va_driver", return_value="iHD"):
            args = gpu_detect.build_browser_gpu_args(True, env)
        self.assertEqual(env["LIBVA_DRIVER_NAME"], "iHD")
        self.assertIn("--ignore-gpu-blocklist", args)
        self.assertIn("--ozone-platform=wayland", args)

    def test_explicit_driver_preserved(self):
        env = {"HOME_KP_CHROME_VAAPI": "1", "LIBVA_DRIVER_NAME": "radeonsi"}
        with mock.patch.object(gpu_detect, "find_render_nodes", return_value=["/dev/dri/renderD128"]):
            args = gpu_detect.build_browser_gpu_args(False, env)
        self.assertEqual(env["LIBVA_DRIVER_NAME"], "radeonsi")
        self.assertNotIn("--ozone-platform=wayland", args)
        self.assertIn("--ignore-gpu-blocklist", args)


if __name__ == "__main__":
    unittest.main()
