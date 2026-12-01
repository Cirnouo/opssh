// Command opssh-agent-helper performs one consented Windows OpenSSH transaction.
package main

import (
	"os"

	"opssh/internal/agentservice"
)

func main() {
	if len(os.Args) > 1 && os.Args[1] == "inspect" {
		if !agentservice.Inspect(os.Args[2:], os.Stdout) {
			os.Exit(1)
		}
		return
	}
	if !agentservice.RunHelper(os.Args[1:]) {
		os.Exit(1)
	}
}
