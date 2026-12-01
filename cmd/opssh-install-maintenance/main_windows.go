// Command opssh-install-maintenance is embedded in Windows Installer's Binary table.
package main

import (
	"context"
	"os"
	"time"

	"opssh/internal/agentservice"
)

func main() {
	args := os.Args[1:]
	ctx, stop := context.WithTimeout(context.Background(), 8*time.Minute)
	defer stop()
	if len(args) == 4 && args[0] == "signal" {
		os.Exit(agentservice.SignalRemoval(ctx, args[1], args[2], args[3]))
	}
	if len(args) != 6 && len(args) != 7 {
		os.Exit(agentservice.RemovalFailed)
	}
	r := agentservice.RemovalRequest{Product: args[1], Scope: args[2], UserSID: args[3], Nonce: args[4], InstallID: args[5]}
	if args[0] == "arm" && len(args) == 7 {
		os.Exit(agentservice.ArmRemoval(ctx, r, args[6]))
	}
	if len(args) != 6 {
		os.Exit(agentservice.RemovalFailed)
	}
	os.Exit(agentservice.InstallerRemoval(ctx, args[0], r))
}
