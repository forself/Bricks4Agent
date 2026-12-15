param([Parameter(Mandatory)][string]$ModelsRoot,[ValidateSet('all','image','video')][string]$Kind='all')
$ErrorActionPreference = 'Stop'
foreach ($group in @(
    @{Kind='image';Repo='Comfy-Org/Wan_2.1_ComfyUI_repackaged';Base='split_files/';Files=@('diffusion_models/wan2.1_t2v_1.3B_fp16.safetensors','vae/wan_2.1_vae.safetensors','text_encoders/umt5_xxl_fp8_e4m3fn_scaled.safetensors')},
    @{Kind='video';Repo='Comfy-Org/MiniMax-H3';Base='';Files=@('diffusion_models/minimax_h3_fl2va_pruned_int8_convrot.safetensors','vae/minimax_h3_video_vae_fp16.safetensors','text_encoders/qwen3vl_32b_minimax_h3_int8_convrot.safetensors','loras/minimax_h3_fl2v_turbo_8step_v1.0_comfyui_bf16.safetensors')}
)) {
if ($Kind -ne 'all' -and $Kind -ne $group.Kind) {continue}
$repo=$group.Repo
$base=$group.Base
$revision = (Invoke-RestMethod "https://huggingface.co/api/models/$repo").sha
foreach ($file in $group.Files) {
    $dir,$name = $file.Split('/')
    $meta = Invoke-RestMethod "https://huggingface.co/api/models/$repo/tree/$revision/$base$dir"
    $item = $meta | Where-Object path -eq "$base$file"
    if ($item.lfs.oid -notmatch '^[0-9a-f]{64}$') { throw 'Missing model checksum' }
    $target = Join-Path $ModelsRoot $file
    [IO.Directory]::CreateDirectory((Split-Path $target)) | Out-Null
    if (Test-Path -LiteralPath $target) {
        if ((Get-FileHash -LiteralPath $target).Hash -eq $item.lfs.oid) { continue }
        throw "Existing model checksum mismatch: $name"
    }
    & curl.exe --fail --location --silent --show-error --retry 2 --continue-at - --output "$target.partial" "https://huggingface.co/$repo/resolve/$revision/$base$file"
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath "$target.partial").Hash -ne $item.lfs.oid) { throw "Model download failed: $name" }
    Move-Item -LiteralPath "$target.partial" -Destination $target
    Write-Output "Verified: $name"
}
}
