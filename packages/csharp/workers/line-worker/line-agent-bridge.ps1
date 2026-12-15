param(
    [string]$Model = "qwen4:35b-a3b-q4_K_M",
    [int]$PollInterval = 2,
    [string]$ConfigPath = ""
)

# Never convert unsigned files into trusted LINE commands or bypass GPU scheduling.
throw "Direct LINE file polling is retired. Use the signed LINE worker via start-sidecar-stack.ps1. Pending files were not read or changed."
