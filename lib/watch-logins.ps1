# 自动监听：游戏退出后立刻捕获快照（后台任务用）
param([string]$Root)
Import-Module "$Root\lib\GenshinCred.psm1" -Force
$log="$Root\logs\watch-$(Get-Date -Format yyyyMMdd).log"
function L($m){ "$(Get-Date -Format 'HH:mm:ss') $m" | Tee-Object -FilePath $log -Append | Out-Host }

L "监听启动"
$seen=@{}
$lastUid=$null
$settledAt=$null
$deadline=(Get-Date).AddHours(3)
while((Get-Date) -lt $deadline){
  $proc = Get-Process -Name YuanShen -ErrorAction SilentlyContinue
  if($proc){
    if($lastUid -eq '__exited__'){ L "游戏重新启动"; $lastUid=$null }
    $u = Get-GenshinLiveUid
    if($u -and $u -ne $lastUid -and $lastUid -ne '__exited__'){
      L "检测到 UID=$u"
      $lastUid=$u
      $settledAt=(Get-Date).AddSeconds(60)
    }
    $settledAt=$null
  } else {
    if($lastUid -and $lastUid -ne '__exited__'){
      # 游戏刚退出
      Start-Sleep -Seconds 12
      $p=Get-ItemProperty 'HKCU:\Software\miHoYo\原神'
      $u=Get-GenshinLiveUid
      $len=$p.'MIHOYOSDK_ADL_PROD_CN_h3123967166'.Length
      L "游戏已退出 UID=$u 凭证=${len}B -> 捕获快照"
      $name="C_$u"
      if($seen.ContainsKey($name)){ $name="C_${u}_$(Get-Date -Format HHmmss)" }
      try{
        $s=New-GenshinCredSnapshot -Name $name -Scope Identity -Force
        $seen[$name]=$true
        L "  已存 $name (值数=$($s.ValueCount))"
        $f=New-GenshinCredSnapshot -Name "${name}_full" -Scope Full -Force
        L "  已存 ${name}_full (值数=$($f.ValueCount))"
      }catch{ L "  捕获失败: $($_.Exception.Message)" }
      $lastUid='__exited__'
    }
  }
  Start-Sleep -Seconds 4
}
L "监听结束"
