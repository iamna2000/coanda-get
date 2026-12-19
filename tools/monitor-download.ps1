<#
Theo dõi một lượt tải của Coanda Get mà không cần Claude chạy liên tục.
Chỉ đọc tệp tiến độ (app lưu 2 giây/lần), không gửi gì qua mạng.

Ghi:
  logs/<ten>-speed.csv   mỗi phút một dòng: tốc độ TB, đã tải, số đoạn đang chạy
  logs/<ten>-report.md   các sự kiện: tốc độ chuyển mức thấp/bình thường/cao, lỗi, xong

Thoát (để đánh thức người xử lý) khi:
  - tốc độ trung bình trong LowWindowMinutes phút < LowMBps  (mã 2)
  - lượt tải chuyển sang Lỗi                                  (mã 3)
  - app không chạy                                              (mã 4)
  - tải xong                                                    (mã 0)
Tạm dừng / chờ trong hàng đợi do người dùng: không coi là sự cố.

Ví dụ:
  powershell -File tools/monitor-download.ps1 -Match ubuntu
#>
param(
    [Parameter(Mandatory)] [string] $Match,
    [double] $LowMBps = 3,
    [double] $HighMBps = 30,
    [double] $NormalMBps = 10,
    [int] $LowWindowMinutes = 3,
    [int] $SampleSeconds = 15,
    [string] $DataDir = "$env:LOCALAPPDATA\IdmFake",
    [string] $LogDir = ''
)

$ErrorActionPreference = 'Stop'
# PowerShell 5.1 chưa gán $PSScriptRoot khi tính giá trị mặc định của tham số, nên đặt ở đây.
if (-not $LogDir) { $LogDir = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) '..\logs' }
$taskFile = Get-ChildItem (Join-Path $DataDir 'tasks\*.json') | Where-Object { (Get-Content $_.FullName -Raw -Encoding utf8) -match [regex]::Escape($Match) } | Select-Object -First 1
if (-not $taskFile) { Write-Output "Khong tim thay luot tai khop '$Match'"; exit 5 }

New-Item -ItemType Directory -Force $LogDir | Out-Null
$safe = ($Match -replace '[^\w.-]', '_')
$csv = Join-Path $LogDir "$safe-speed.csv"
$report = Join-Path $LogDir "$safe-report.md"
if (-not (Test-Path $csv)) { 'thoi_gian,MBps_TB_1phut,da_tai_GB,tong_GB,doan_dang_chay,trang_thai' | Set-Content $csv -Encoding utf8 }

function Read-Task {
    # Tệp được ghi nguyên tử (tmp + đổi tên) nhưng vẫn có thể bắt đúng lúc đổi tên: thử lại vài lần.
    for ($i = 0; $i -lt 5; $i++) {
        try { return Get-Content $taskFile.FullName -Raw -Encoding utf8 | ConvertFrom-Json } catch { Start-Sleep -Milliseconds 300 }
    }
    throw "Khong doc duoc $($taskFile.FullName)"
}
function Get-Done($t) { [long](($t.Segments | ForEach-Object { $_.Position - $_.Start } | Measure-Object -Sum).Sum) }
function Add-Event([string] $text) {
    $line = "- {0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text
    Add-Content $report $line -Encoding utf8
    Write-Output $line
}
function Get-Band([double] $mbps) { if ($mbps -lt $NormalMBps) { 'thap' } elseif ($mbps -ge $HighMBps) { 'cao' } else { 'binh thuong' } }
function Get-SegmentDetail($prev, $cur, [double] $seconds) {
    $parts = for ($i = 0; $i -lt $cur.Segments.Count; $i++) {
        $p = if ($prev -and $i -lt $prev.Segments.Count) { $prev.Segments[$i].Position } else { $cur.Segments[$i].Position }
        '{0:N0}' -f (($cur.Segments[$i].Position - $p) / $seconds / 1KB)
    }
    'KB/s tung doan: ' + ($parts -join ' ')
}

$t = Read-Task
if (-not (Test-Path $report)) { "# Theo doi tai: $($t.FileName)`n`nNguong: thap < $NormalMBps MB/s, cao >= $HighMBps MB/s, su co < $LowMBps MB/s trong $LowWindowMinutes phut.`n" | Set-Content $report -Encoding utf8 }
Add-Event ("Bat dau theo doi: da tai {0:N2}/{1:N2} GB, trang thai {2}" -f ((Get-Done $t) / 1GB), ($t.TotalSize / 1GB), $t.Status)

$samples = New-Object System.Collections.Generic.List[object]   # (thời điểm, byte đã tải) khi đang tải
$band = $null; $minuteStart = Get-Date; $minuteBytes = Get-Done $t; $prevTask = $t
$peak = 0.0; $lowest = [double]::MaxValue

while ($true) {
    Start-Sleep -Seconds $SampleSeconds
    if (-not (Get-Process CoandaGet -ErrorAction SilentlyContinue)) { Add-Event 'SU CO: app Coanda Get khong chay.'; exit 4 }
    $t = Read-Task
    $now = Get-Date; $done = Get-Done $t

    if ($t.Status -eq 'Completed') {
        Add-Event ("XONG. Toc do cao nhat (TB 1 phut) {0:N1} MB/s, thap nhat {1:N1} MB/s." -f $peak, ($(if ($lowest -eq [double]::MaxValue) { 0 } else { $lowest })))
        exit 0
    }
    if ($t.Status -eq 'Error') { Add-Event "SU CO: luot tai bao loi: $($t.Message)"; exit 3 }
    if ($t.Status -ne 'Downloading') {
        # Người dùng tạm dừng hoặc đang chờ lượt: bỏ mẫu cũ để không tính thành tốc độ thấp.
        if ($samples.Count -gt 0) { Add-Event "Trang thai chuyen sang $($t.Status): tam ngung danh gia toc do." }
        $samples.Clear(); $band = $null; $minuteStart = $now; $minuteBytes = $done; $prevTask = $t
        continue
    }

    $samples.Add([pscustomobject]@{ At = $now; Bytes = $done })
    # Giữ lại đúng một mẫu ở trước mốc cửa sổ, để khoảng đo đạt đủ LowWindowMinutes (bỏ hết mẫu cũ thì khoảng luôn hụt).
    while ($samples.Count -gt 2 -and ($now - $samples[1].At).TotalMinutes -ge $LowWindowMinutes) { $samples.RemoveAt(0) }

    $minuteSeconds = ($now - $minuteStart).TotalSeconds
    if ($minuteSeconds -ge 60) {
        $mbps = ($done - $minuteBytes) / $minuteSeconds / 1MB
        $running = 0; for ($i = 0; $i -lt $t.Segments.Count; $i++) { if ($t.Segments[$i].Position -ne $prevTask.Segments[$i].Position) { $running++ } }
        '{0:yyyy-MM-dd HH:mm:ss},{1:0.00},{2:0.000},{3:0.000},{4},{5}' -f $now, $mbps, ($done / 1GB), ($t.TotalSize / 1GB), $running, $t.Status |
            Add-Content $csv -Encoding utf8
        if ($mbps -gt $peak) { $peak = $mbps }
        if ($mbps -lt $lowest) { $lowest = $mbps }
        $newBand = Get-Band $mbps
        if ($newBand -ne $band) {
            Add-Event ("Toc do {0}: {1:N1} MB/s (da tai {2:N2} GB). {3}" -f $newBand, $mbps, ($done / 1GB), (Get-SegmentDetail $prevTask $t $minuteSeconds))
            $band = $newBand
        }
        $minuteStart = $now; $minuteBytes = $done; $prevTask = $t
    }

    $span = ($now - $samples[0].At).TotalMinutes
    if ($span -ge $LowWindowMinutes) {
        $avg = ($done - $samples[0].Bytes) / ($span * 60) / 1MB
        if ($avg -lt $LowMBps) {
            Add-Event ("SU CO: toc do TB {0} phut chi {1:N2} MB/s. Thong bao: {2}" -f $LowWindowMinutes, $avg, $t.Message)
            exit 2
        }
    }
}
