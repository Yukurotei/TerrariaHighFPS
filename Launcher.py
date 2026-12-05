import tkinter as tk
from tkinter import messagebox, ttk, filedialog
import subprocess
import os
import shutil
import threading
import sys
import json
import platform
import hashlib

WORK_DIR = os.path.dirname(os.path.abspath(__file__))
PATCHER_EXE = os.path.join(WORK_DIR, "Patcher.exe")
CONFIG_FILE = os.path.join(WORK_DIR, "config.json")

IS_WINDOWS = platform.system() == "Windows"
IS_MAC = platform.system() == "Darwin"
IS_LINUX = platform.system() == "Linux"

# FNA3D tries SDL_GPU (Vulkan on Linux) first, and its CPU-side work -- encoding
# every draw call -- runs on Terraria's main thread. Mesa's OpenGL drivers can
# move that work onto a thread of their own (mesa_glthread). The Vulkan path
# has no equivalent, so this is the one rendering cost that can leave the main
# thread without touching the game.
BACKEND_CHOICES = [
    ("Vulkan (default)", "vulkan"),
    ("OpenGL + threaded driver", "gl-threaded"),
]

# Full relights per second (TERRARIA_LIGHTING_HZ). 15 is vanilla's rate at 60 FPS;
# 0 is the old behaviour of one lighting stage per drawn frame.
LIGHTING_CHOICES = [
    ("15 Hz - vanilla, fastest", 15),
    ("30 Hz", 30),
    ("60 Hz - smoothest light", 60),
    ("Every frame - old behaviour", 0),
]
DEFAULT_LIGHTING_HZ = 15

class TerrariaLauncher:
    def __init__(self, root, steam_command=None):
        self.root = root
        self.steam_command = steam_command
        self.root.title("Terraria High FPS Launcher")
        self.root.geometry("400x650")
        self.root.resizable(False, False)
        
        self.game_dir = self.load_game_dir()
        self.max_fps = self.load_max_fps()
        self.motion_smoothing = self.load_motion_smoothing()
        self.lighting_hz = self._config_get("lighting_hz", DEFAULT_LIGHTING_HZ)
        self.gc_nursery = bool(self._config_get("gc_nursery", True))
        self.backend = self._config_get("graphics_backend", "vulkan")

        self.setup_ui()
        self.check_status()

    def load_game_dir(self):
        if IS_WINDOWS:
            default_dirs = [r"C:\Program Files (x86)\Steam\steamapps\common\Terraria"]
        elif IS_MAC:
            resources = "Terraria.app/Contents/Resources"
            default_dirs = [
                os.path.join(os.path.expanduser("~/Library/Application Support/Steam/steamapps/common/Terraria"), resources),
            ]
        else:
            default_dirs = ["/data/SteamLibrary/steamapps/common/Terraria"]

        # Try loading from config
        if os.path.exists(CONFIG_FILE):
            try:
                with open(CONFIG_FILE, 'r') as f:
                    config = json.load(f)
                    saved_dir = config.get("game_dir", "")
                    if os.path.exists(os.path.join(saved_dir, "Terraria.exe")):
                        return saved_dir
            except:
                pass

        # Try defaults
        for default_dir in default_dirs:
            if os.path.exists(os.path.join(default_dir, "Terraria.exe")):
                self.save_game_dir(default_dir)
                return default_dir

        # Ask user
        return self.prompt_for_directory()

    def resolve_mac_dir(self, selected_dir):
        """If user selects the Terraria Steam folder or .app bundle, resolve to Resources."""
        candidates = [
            selected_dir,
            os.path.join(selected_dir, "Terraria.app/Contents/Resources"),
            os.path.join(selected_dir, "Contents/Resources"),
        ]
        for path in candidates:
            if os.path.exists(os.path.join(path, "Terraria.exe")):
                return path
        return selected_dir

    def prompt_for_directory(self):
        if IS_MAC:
            msg = "Could not automatically find Terraria. Please select your 'Terraria' folder inside Steam (usually ~/Library/Application Support/Steam/steamapps/common/Terraria)."
        else:
            msg = "Could not automatically find Terraria. Please select your 'Terraria' installation folder (where Terraria.exe is located)."
        messagebox.showinfo("Select Terraria Folder", msg)
        while True:
            selected_dir = filedialog.askdirectory(title="Select Terraria Directory")
            if not selected_dir:
                sys.exit(0)

            resolved = self.resolve_mac_dir(selected_dir) if IS_MAC else selected_dir
            if os.path.exists(os.path.join(resolved, "Terraria.exe")):
                self.save_game_dir(resolved)
                return resolved
            else:
                messagebox.showerror("Error", "Terraria.exe not found in that folder. Please try again.")

    def load_max_fps(self):
        if os.path.exists(CONFIG_FILE):
            try:
                with open(CONFIG_FILE, 'r') as f:
                    return json.load(f).get("max_fps", 500)
            except:
                pass
        return 500

    def load_motion_smoothing(self):
        if os.path.exists(CONFIG_FILE):
            try:
                with open(CONFIG_FILE, 'r') as f:
                    return bool(json.load(f).get("motion_smoothing", True))
            except:
                pass
        return True

    def _config_get(self, key, default):
        if os.path.exists(CONFIG_FILE):
            try:
                with open(CONFIG_FILE, 'r') as f:
                    return json.load(f).get(key, default)
            except:
                pass
        return default

    @staticmethod
    def lighting_label(hz):
        for label, value in LIGHTING_CHOICES:
            if value == hz:
                return label
        return f"{hz} Hz"

    @staticmethod
    def lighting_hz_from_label(label):
        for choice, value in LIGHTING_CHOICES:
            if choice == label:
                return value
        try:
            return int(label.split()[0])
        except (ValueError, IndexError):
            return DEFAULT_LIGHTING_HZ

    def save_config(self):
        try:
            config = {}
            if os.path.exists(CONFIG_FILE):
                with open(CONFIG_FILE, 'r') as f:
                    config = json.load(f)
            config["game_dir"] = self.game_dir
            config["max_fps"] = self.max_fps
            config["motion_smoothing"] = self.motion_smoothing
            config["lighting_hz"] = self.lighting_hz
            config["gc_nursery"] = self.gc_nursery
            config["graphics_backend"] = self.backend
            with open(CONFIG_FILE, 'w') as f:
                json.dump(config, f)
        except:
            pass

    def save_game_dir(self, path):
        self.game_dir = path
        self.save_config()

    def change_directory(self):
        new_dir = filedialog.askdirectory(title="Select Terraria Directory")
        if not new_dir:
            return
        resolved = self.resolve_mac_dir(new_dir) if IS_MAC else new_dir
        if os.path.exists(os.path.join(resolved, "Terraria.exe")):
            self.game_dir = resolved
            self.save_game_dir(resolved)
            self.check_status()
            messagebox.showinfo("Success", "Game directory updated successfully!")
        else:
            messagebox.showerror("Error", "Terraria.exe not found in that folder.")

    def setup_ui(self):
        style = ttk.Style()
        style.configure("TButton", padding=6, font=("Helvetica", 10))
        
        main_frame = ttk.Frame(self.root, padding="20")
        main_frame.pack(fill=tk.BOTH, expand=True)

        ttk.Label(main_frame, text="Terraria 1.4.5 High FPS", font=("Helvetica", 16, "bold")).pack(pady=5)
        
        self.status_label = ttk.Label(main_frame, text="Status: Unknown", font=("Helvetica", 10))
        self.status_label.pack(pady=5)

        self.btn_launch_highfps = ttk.Button(main_frame, text="Launch High FPS (True Smooth)", command=self.launch_highfps)
        self.btn_launch_highfps.pack(fill=tk.X, pady=5)

        self.btn_launch_gpubatch = ttk.Button(main_frame, text="Launch High FPS + GPU Batch (Beta)", command=self.launch_gpubatch)
        self.btn_launch_gpubatch.pack(fill=tk.X, pady=5)

        self.btn_launch_vanilla = ttk.Button(main_frame, text="Launch Vanilla (60 FPS)", command=self.launch_vanilla)
        self.btn_launch_vanilla.pack(fill=tk.X, pady=5)

        self.btn_patch = ttk.Button(main_frame, text="Update/Create Patch", command=self.create_patch)
        self.btn_patch.pack(fill=tk.X, pady=5)

        self.btn_gpubatch_patch = ttk.Button(main_frame, text="Update/Create GPU Batch Patch", command=self.create_gpubatch_patch)
        self.btn_gpubatch_patch.pack(fill=tk.X, pady=5)

        ttk.Separator(main_frame, orient='horizontal').pack(fill=tk.X, pady=5)
        
        self.btn_change_dir = ttk.Button(main_frame, text="Change Game Directory", command=self.change_directory)
        self.btn_change_dir.pack(fill=tk.X, pady=5)

        fps_frame = ttk.Frame(main_frame)
        fps_frame.pack(fill=tk.X, pady=2)
        ttk.Label(fps_frame, text="Max FPS:").pack(side=tk.LEFT)
        self.fps_var = tk.StringVar(value=str(self.max_fps))
        fps_entry = ttk.Entry(fps_frame, textvariable=self.fps_var, width=6)
        fps_entry.pack(side=tk.LEFT, padx=5)
        ttk.Label(fps_frame, text="(0 = unlimited, default 500)", font=("Helvetica", 8)).pack(side=tk.LEFT)

        self.smooth_var = tk.BooleanVar(value=self.motion_smoothing)
        ttk.Checkbutton(main_frame, text="Motion smoothing (interpolate between real ticks)",
                        variable=self.smooth_var).pack(anchor=tk.W, pady=2)
        ttk.Label(main_frame, text="Off = reconstruct motion from velocity (old behaviour).",
                  font=("Helvetica", 8)).pack(anchor=tk.W)

        light_frame = ttk.Frame(main_frame)
        light_frame.pack(fill=tk.X, pady=2)
        ttk.Label(light_frame, text="Lighting refresh:").pack(side=tk.LEFT)
        self.lighting_var = tk.StringVar(value=self.lighting_label(self.lighting_hz))
        light_values = [label for label, _ in LIGHTING_CHOICES]
        if self.lighting_var.get() not in light_values:
            light_values.append(self.lighting_var.get())
        ttk.Combobox(light_frame, textvariable=self.lighting_var, values=light_values,
                     state="readonly", width=26).pack(side=tk.LEFT, padx=5)
        ttk.Label(main_frame, text="How often the world is relit and redrawn. Lower = less CPU per frame.",
                  font=("Helvetica", 8)).pack(anchor=tk.W)

        # MONO_GC_PARAMS only means something to the Mono runtime the Linux and
        # macOS builds run on; Windows Terraria runs on .NET Framework.
        self.gc_var = tk.BooleanVar(value=self.gc_nursery)
        if not IS_WINDOWS:
            ttk.Checkbutton(main_frame, text="Bigger GC nursery (fewer stutters)",
                            variable=self.gc_var).pack(anchor=tk.W, pady=2)

        backend_label = next((label for label, value in BACKEND_CHOICES if value == self.backend),
                             BACKEND_CHOICES[0][0])
        self.backend_var = tk.StringVar(value=backend_label)
        if IS_LINUX:
            backend_frame = ttk.Frame(main_frame)
            backend_frame.pack(fill=tk.X, pady=2)
            ttk.Label(backend_frame, text="Graphics backend:").pack(side=tk.LEFT)
            ttk.Combobox(backend_frame, textvariable=self.backend_var, state="readonly", width=24,
                         values=[label for label, _ in BACKEND_CHOICES]).pack(side=tk.LEFT, padx=5)

        if self.steam_command:
            ttk.Label(main_frame, text="Mode: Steam Integration Active", foreground="blue").pack(pady=5)

        ttk.Label(main_frame, text="Note: Turn 'Frame Skip' OFF in game settings.", font=("Helvetica", 8, "italic")).pack(side=tk.BOTTOM, pady=5)

    def check_status(self):
        vanilla_bak = os.path.join(self.game_dir, "Terraria.exe.vanilla")
        if os.path.exists(vanilla_bak):
            self.status_label.config(text="Status: Ready (Backups exist)", foreground="green")
        else:
            self.status_label.config(text="Status: Initial Run (Will backup on first launch)", foreground="orange")

    def _md5(self, path):
        try:
            h = hashlib.md5()
            with open(path, 'rb') as f:
                for chunk in iter(lambda: f.read(1 << 20), b''):
                    h.update(chunk)
            return h.hexdigest()
        except Exception:
            return None

    # Every exe our patcher writes references our logic assembly by name, and
    # vanilla never does. That answers "is this one of ours?" from the file
    # itself, for any build -- not just the patch outputs currently on disk.
    PATCH_MARKERS = (b"HighFPSLogic", b"GpuBatchLogic")

    def _is_patched(self, path):
        try:
            with open(path, 'rb') as f:
                data = f.read()
        except Exception:
            return False
        return any(marker in data for marker in self.PATCH_MARKERS)

    def _clean_source_exe(self):
        """The vanilla exe to patch from, or None -- after telling the user --
        when the only one available is itself a patched build."""
        target_exe  = os.path.join(self.game_dir, "Terraria.exe")
        vanilla_bak = os.path.join(self.game_dir, "Terraria.exe.vanilla")
        if not os.path.exists(vanilla_bak) and not self._is_patched(target_exe):
            shutil.copy2(target_exe, vanilla_bak)
        if os.path.exists(vanilla_bak) and not self._is_patched(vanilla_bak):
            return vanilla_bak
        messagebox.showerror("Error",
            "No clean Terraria.exe to patch from: the vanilla backup is itself a patched build.\n\n"
            "In Steam: right-click Terraria > Properties > Installed Files > "
            "Verify integrity of game files, then patch again.")
        return None

    def sync_vanilla_backup(self):
        """Refresh the vanilla backups when Steam has updated the game.

        Steam overwrites Terraria.exe on every game update. Patching always
        sourced from Terraria.exe.vanilla, and that backup was only ever taken
        once -- so after an update the launcher rebuilt the patch from the OLD
        exe and copied it back over Steam's new one, silently pinning the
        install to whatever version was first backed up.

        A file we did not write is a file Steam wrote. If Terraria.exe matches
        neither the backup nor any patch output we produced, the game updated:
        retake the backup and drop the now-stale patch outputs so they get
        rebuilt against the new version.
        """
        exe          = os.path.join(self.game_dir, "Terraria.exe")
        vanilla_bak  = os.path.join(self.game_dir, "Terraria.exe.vanilla")
        highfps_exe  = os.path.join(self.game_dir, "Terraria.exe.highfps")
        gpubatch_exe = os.path.join(self.game_dir, "Terraria.exe.gpubatch")
        fna          = os.path.join(self.game_dir, "FNA.dll")
        fna_vanilla  = os.path.join(self.game_dir, "FNA.dll.vanilla")
        fna_gpubatch = os.path.join(self.game_dir, "FNA.dll.gpubatch")

        if not os.path.exists(exe):
            return False
        if not os.path.exists(vanilla_bak):
            if not self._is_patched(exe):
                shutil.copy2(exe, vanilla_bak)
            return False

        ours = set()
        for p in (vanilla_bak, highfps_exe, gpubatch_exe):
            if os.path.exists(p):
                ours.add(self._md5(p))
        if self._md5(exe) in ours:
            return False
        # Once the patch outputs are rebuilt, an exe installed from the previous
        # build matches none of them -- but it is still ours, not a Steam update.
        # Taking it for one copied a patched exe over the vanilla backup, and the
        # next patch was built on top of it, so every hook ran twice.
        if self._is_patched(exe):
            return False

        # Steam replaced Terraria.exe.
        shutil.copy2(exe, vanilla_bak)
        for stale in (highfps_exe, gpubatch_exe, fna_gpubatch):
            try:
                if os.path.exists(stale):
                    os.remove(stale)
            except Exception:
                pass

        # FNA.dll ships alongside and may or may not have changed. Only retake
        # it when it is neither our backup nor the GPU-batch build we wrote.
        if os.path.exists(fna):
            fna_ours = set()
            for p in (fna_vanilla, fna_gpubatch):
                if os.path.exists(p):
                    fna_ours.add(self._md5(p))
            if self._md5(fna) not in fna_ours:
                shutil.copy2(fna, fna_vanilla)
        return True

    def create_patch(self):
        def run():
            try:
                self.status_label.config(text="Status: Patching...", foreground="blue")
                self.sync_vanilla_backup()

                # Always patch from vanilla to avoid double-patching
                source_exe = self._clean_source_exe()
                if source_exe is None:
                    self.status_label.config(text="Status: Patch Failed", foreground="red")
                    return

                output_exe = os.path.join(self.game_dir, "Terraria.exe.highfps")
                logic_dll_src = os.path.join(WORK_DIR, "HighFPSLogic.dll")
                logic_dll_dst = os.path.join(self.game_dir, "HighFPSLogic.dll")
                
                shutil.copy2(logic_dll_src, logic_dll_dst)
                
                cmd = [PATCHER_EXE, source_exe, output_exe, logic_dll_dst]
                if not IS_WINDOWS:
                    cmd.insert(0, "mono")
                    
                result = subprocess.run(cmd, capture_output=True, text=True)
                try:
                    with open(os.path.join(WORK_DIR, "patcher.log"), "w") as logf:
                        logf.write("=== STDOUT ===\n" + result.stdout + "\n=== STDERR ===\n" + result.stderr)
                except Exception:
                    pass

                if "Success!" in result.stdout:
                    # Copy version-fixed DLL back so the launch-time copy stays correct
                    shutil.copy2(logic_dll_dst, logic_dll_src)
                    messagebox.showinfo("Success", "High FPS patch created successfully!\n(Uses Native Accumulator Logic)")
                    self.status_label.config(text="Status: Patch Updated", foreground="green")
                else:
                    messagebox.showerror("Error", f"Patching failed:\n{result.stdout}\n{result.stderr}")
                    self.status_label.config(text="Status: Patch Failed", foreground="red")
            except Exception as e:
                messagebox.showerror("Error", str(e))

        threading.Thread(target=run).start()

    def create_gpubatch_patch(self):
        def run():
            try:
                self.status_label.config(text="Status: Creating GPU Batch Patch...", foreground="blue")
                self.sync_vanilla_backup()

                source_exe = self._clean_source_exe()
                if source_exe is None:
                    self.status_label.config(text="Status: GPU Batch Patch Failed", foreground="red")
                    return

                output_exe       = os.path.join(self.game_dir, "Terraria.exe.gpubatch")
                logic_dll_src    = os.path.join(WORK_DIR, "GpuBatchLogic.dll")
                logic_dll_dst    = os.path.join(self.game_dir, "GpuBatchLogic.dll")

                if not os.path.exists(logic_dll_src):
                    messagebox.showerror("Error", "GpuBatchLogic.dll not found.\nBuild it first with mcs.")
                    self.status_label.config(text="Status: GPU Batch DLL Missing", foreground="red")
                    return

                shutil.copy2(logic_dll_src, logic_dll_dst)

                cmd = [PATCHER_EXE, source_exe, output_exe, logic_dll_dst, "--gpu-batch"]
                if not IS_WINDOWS:
                    cmd.insert(0, "mono")

                result = subprocess.run(cmd, capture_output=True, text=True)

                if "Success!" in result.stdout:
                    # Copy version-fixed DLL back so the launch-time copy stays correct
                    shutil.copy2(logic_dll_dst, logic_dll_src)
                    messagebox.showinfo("Success", "GPU Batch patch created successfully!")
                    self.status_label.config(text="Status: GPU Batch Patch Updated", foreground="green")
                else:
                    messagebox.showerror("Error", f"GPU Batch patching failed:\n{result.stdout}\n{result.stderr}")
                    self.status_label.config(text="Status: GPU Batch Patch Failed", foreground="red")
            except Exception as e:
                messagebox.showerror("Error", str(e))

        threading.Thread(target=run).start()

    def launch_vanilla(self):
        self.launch(use_highfps=False)

    def launch_highfps(self):
        self.launch(use_highfps=True)

    def launch_gpubatch(self):
        self.launch(use_highfps=True, use_gpubatch=True)

    def launch(self, use_highfps, use_gpubatch=False):
        # Catch a Steam update before anything gets copied over Terraria.exe.
        self.sync_vanilla_backup()
        exe_path    = os.path.join(self.game_dir, "Terraria.exe")
        vanilla_bak = os.path.join(self.game_dir, "Terraria.exe.vanilla")
        highfps_exe = os.path.join(self.game_dir, "Terraria.exe.highfps")
        gpubatch_exe = os.path.join(self.game_dir, "Terraria.exe.gpubatch")
        fna_path    = os.path.join(self.game_dir, "FNA.dll")
        fna_vanilla = os.path.join(self.game_dir, "FNA.dll.vanilla")
        fna_gpubatch = os.path.join(self.game_dir, "FNA.dll.gpubatch")

        # 1. Backup if needed -- never from a patched exe
        if not os.path.exists(vanilla_bak) and not self._is_patched(exe_path):
            shutil.copy2(exe_path, vanilla_bak)
        if use_gpubatch and os.path.exists(fna_path) and not os.path.exists(fna_vanilla):
            shutil.copy2(fna_path, fna_vanilla)

        # 2. Prepare EXE + FNA.dll
        if use_gpubatch:
            if not os.path.exists(gpubatch_exe) or not os.path.exists(fna_gpubatch):
                self.create_gpubatch_patch()
                return
            shutil.copy2(gpubatch_exe, exe_path)
            shutil.copy2(fna_gpubatch, fna_path)
        elif use_highfps:
            if not os.path.exists(highfps_exe):
                self.create_patch()
                return
            shutil.copy2(highfps_exe, exe_path)
            if os.path.exists(fna_vanilla):
                shutil.copy2(fna_vanilla, fna_path)  # restore vanilla FNA for non-gpu mode
        else:
            shutil.copy2(vanilla_bak, exe_path)
            if os.path.exists(fna_vanilla):
                shutil.copy2(fna_vanilla, fna_path)  # restore vanilla FNA

        # 3. Launch
        try:
            self.max_fps = int(self.fps_var.get())
        except ValueError:
            self.max_fps = 500
        self.motion_smoothing = bool(self.smooth_var.get())
        self.lighting_hz = self.lighting_hz_from_label(self.lighting_var.get())
        self.gc_nursery = bool(self.gc_var.get())
        self.backend = dict(BACKEND_CHOICES).get(self.backend_var.get(), "vulkan")
        self.save_config()

        launch_env = os.environ.copy()
        if use_highfps:
            launch_env["TERRARIA_MAX_FPS"] = str(self.max_fps)
            launch_env["TERRARIA_MOTION_SMOOTHING"] = "1" if self.motion_smoothing else "0"
            launch_env["TERRARIA_LIGHTING_HZ"] = str(self.lighting_hz)
            # Terraria keeps every world tile as its own heap object -- 5 to 20
            # million of them -- so a full garbage collection has a huge heap to
            # walk and shows up as a hitch. Full collections are driven by what
            # minor ones promote: Mono's default 4 MB nursery fills quickly, and
            # everything alive at that instant is moved to the old generation.
            # A bigger nursery collects less often, but each pause grows with it.
            # Measured on an 11.5M-object heap: 4 MB 0.55 ms, 16 MB 0.85 ms,
            # 64 MB 2.0 ms. 16 MB is 4x fewer collections with every pause still
            # under a millisecond. A user-set MONO_GC_PARAMS always wins.
            if self.gc_nursery and not IS_WINDOWS and "MONO_GC_PARAMS" not in launch_env:
                launch_env["MONO_GC_PARAMS"] = "nursery-size=16m"
            # GpuBatcher issues raw OpenGL calls that only stay inert because the
            # default Vulkan path has no GL context; under OpenGL they would run
            # and misdraw. So GPU-batch launches never get the GL backend.
            if (IS_LINUX and self.backend == "gl-threaded" and not use_gpubatch
                    and "FNA3D_FORCE_DRIVER" not in launch_env):
                launch_env["FNA3D_FORCE_DRIVER"] = "OpenGL"
                launch_env.setdefault("mesa_glthread", "true")

        self.status_label.config(text="Status: Game Running...", foreground="blue")
        try:
            if self.steam_command:
                # Steam Mode: Execute the command Steam gave us
                print("DEBUG steam_command:", self.steam_command)
                subprocess.Popen(self.steam_command, cwd=self.game_dir, env=launch_env)
            else:
                # CLI Mode: Run the standard launcher
                if IS_WINDOWS:
                    subprocess.Popen([exe_path], cwd=self.game_dir, env=launch_env)
                elif IS_MAC:
                    mac_launcher = os.path.normpath(os.path.join(self.game_dir, "..", "MacOS", "Terraria"))
                    subprocess.Popen([mac_launcher], cwd=self.game_dir, env=launch_env)
                else:
                    subprocess.Popen([os.path.join(self.game_dir, "Terraria")], cwd=self.game_dir, env=launch_env)
            
            # Close launcher after launching game to avoid confusion
            self.root.destroy()
        except Exception as e:
            messagebox.showerror("Launch Error", str(e))

if __name__ == "__main__":
    # If arguments are passed, we assume Steam is launching us
    steam_cmd = sys.argv[1:] if len(sys.argv) > 1 else None
    root = tk.Tk()
    app = TerrariaLauncher(root, steam_command=steam_cmd)
    root.mainloop()
