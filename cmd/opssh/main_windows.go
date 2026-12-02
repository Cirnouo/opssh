package main

import (
	"os"
	"os/exec"
	"path/filepath"

	"golang.org/x/sys/windows"
)

func main() {
	self, err := os.Executable()
	if err == nil && filepath.IsAbs(self) {
		runtimeDir := filepath.Join(filepath.Dir(self), "opssh-runtime")
		tray := exec.Command(filepath.Join(runtimeDir, "opssh-tray.exe"), os.Args[1:]...)
		tray.Dir = runtimeDir
		if tray.Start() == nil {
			_ = tray.Process.Release()
			return
		}
	}
	text, _ := windows.UTF16PtrFromString("Could not start opssh. Keep the opssh-runtime folder beside opssh.exe.\n\n无法启动 opssh。请将 opssh-runtime 文件夹与 opssh.exe 放在同一目录。")
	title, _ := windows.UTF16PtrFromString("opssh")
	_, _ = windows.MessageBox(0, text, title, windows.MB_OK|windows.MB_ICONERROR)
	os.Exit(1)
}
