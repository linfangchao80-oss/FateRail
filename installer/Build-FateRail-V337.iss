; 双游账号助手 V3.3.6 独立并存版 Inno Setup 6 安装脚本
; 说明：
; 1. 使用全新独立 AppId，默认安装到 {autopf}\DualGameAssistant-V3.3.6，与 V3.3.5 完全并存；
; 2. 所有脚本/模块直接取自 work\source 与 work\publish-v336，仅 StarRail\pwsh 取自便携运行时；
; 3. 严禁包含任何个人账号数据、凭证、配置或日志；accounts.json 仅使用空模板且 onlyifdoesntexist uninsneveruninstall；
; 4. 安装时检测目标目录内运行中的程序并温和提示手动退出，绝不强杀进程；
; 5. 卸载时严格比对计划任务执行路径与当前 {app}\app\GenshinMulti.App.exe 一致才删除，绝不误删原版 V3.3.5 任务。

#ifndef AppVer
  #define AppVer "3.3.7"
#endif
#ifndef SourceDir
  #define SourceDir "..\source"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish-v337"
#endif
#ifndef PwshDir
  #define PwshDir "payload\双游账号助手-四模式定时版\StarRail\pwsh"
#endif
#ifndef VcRedistFile
  #define VcRedistFile "..\gs\_installer\_redist\VC_redist.x64.exe"
#endif
#ifndef OutputDirPath
  #define OutputDirPath "..\..\outputs\v3.3.7"
#endif
#ifndef OutputBaseName
  #define OutputBaseName "星缘巡航-V" + AppVer + "-安装程序-x64"
#endif
#define Title "星缘巡航 V" + AppVer
#define Exe "{app}\app\GenshinMulti.App.exe"

[Setup]
; 全新独立 AppId（与 V3.3.5 的 {CA6C8889-457F-46CA-AC80-7B78569683FA} 完全隔离）
AppId={{8F3C2E91-7B4A-4D62-9E15-3A8C6F2B4D10}
AppName={#Title}
AppVersion=V{#AppVer}
AppVerName={#Title}
DefaultDirName={autopf}\FateRail-V{#AppVer}
DefaultGroupName={#Title}
UsePreviousAppDir=no
UsePreviousGroup=no
AllowNoIcons=yes
DisableProgramGroupPage=auto
DisableDirPage=no
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDirPath}
OutputBaseFilename={#OutputBaseName}
Compression=lzma2/fast
SolidCompression=yes
SetupIconFile={#SourceDir}\ui-winui3\Assets\app-icon.ico
UninstallDisplayIcon={app}\app\Assets\app-icon.ico
UninstallDisplayName={#Title}
VersionInfoVersion={#AppVer}.0
VersionInfoDescription=星缘巡航（FateRail）V{#AppVer} 安装程序
WizardStyle=modern
ShowLanguageDialog=no
; 禁止自动强关或通过重启管理器静默关闭运行中程序，由 [Code] 温和提示用户手动退出
CloseApplications=no
RestartApplications=no

[Languages]
Name: "chs"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式（{#Title}）"; GroupDescription: "快捷方式"

[Files]
Source: "{#VcRedistFile}"; Flags: dontcopy
Source: "{#PublishDir}\*"; DestDir: "{app}\app"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\lib\*"; DestDir: "{app}\lib"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\StarRail\core\*"; DestDir: "{app}\StarRail\core"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\StarRail\lib\*"; DestDir: "{app}\StarRail\lib"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PwshDir}\*"; DestDir: "{app}\StarRail\pwsh"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\accounts.template.json"; DestName: "accounts.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#SourceDir}\StarRail\accounts.template.json"; DestName: "accounts.json"; DestDir: "{app}\StarRail"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "使用说明-V3.3.7.txt"; DestName: "使用说明.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Run-MultiDaily.ps1"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; 仅精确清理已知旧废弃程序文件（若用户手动选择覆盖旧目录），绝不触碰用户数据目录
Type: files; Name: "{app}\lib\StarRailCred.psm1"
Type: files; Name: "{app}\app\mscordaccore_amd64_amd64_10.0.1426.52326.dll"

[Icons]
Name: "{autodesktop}\{#Title}"; Filename: "{#Exe}"; WorkingDir: "{app}\app"; IconFilename: "{app}\app\Assets\app-icon.ico"; Tasks: desktopicon
Name: "{group}\{#Title}"; Filename: "{#Exe}"; WorkingDir: "{app}\app"; IconFilename: "{app}\app\Assets\app-icon.ico"
Name: "{group}\使用说明"; Filename: "{app}\使用说明.txt"
Name: "{group}\卸载{#Title}"; Filename: "{uninstallexe}"

[Run]
Filename: "{#Exe}"; Description: "启动 {#Title}"; WorkingDir: "{app}\app"; Flags: postinstall nowait skipifsilent shellexec runascurrentuser unchecked

[Code]
function NormalizeWinPath(const Raw: String): String;
var
  S: String;
begin
  S := Trim(Raw);
  while (Length(S) >= 2) and (S[1] = '"') and (S[Length(S)] = '"') do
    S := Trim(Copy(S, 2, Length(S) - 2));
  StringChangeEx(S, '/', '\', True);
  while (Length(S) > 3) and (S[Length(S)] = '\') do
    S := Copy(S, 1, Length(S) - 1);
  Result := S;
end;

function PathStartsWithDir(const CandidatePath, BaseDir: String): Boolean;
var
  NormCand, NormBase: String;
begin
  Result := False;
  NormCand := Lowercase(NormalizeWinPath(CandidatePath));
  NormBase := Lowercase(NormalizeWinPath(BaseDir));
  if (NormCand = '') or (NormBase = '') then
    exit;
  if NormCand = NormBase then begin
    Result := True;
    exit;
  end;
  if Pos(NormBase + '\', NormCand) = 1 then
    Result := True;
end;

function SafeVarToStr(const V: Variant): String;
begin
  if VarIsNull(V) or VarIsEmpty(V) then
    Result := ''
  else
    Result := String(V);
end;

function FindRunningProcessesInDir(const TargetDir: String): String;
var
  Locator, Wmi, Procs, Proc: Variant;
  NormDir, LowerDir, Name, ExePath, CmdLine, Line: String;
  i, Count: Integer;
begin
  Result := '';
  NormDir := NormalizeWinPath(TargetDir);
  if NormDir = '' then
    exit;
  LowerDir := Lowercase(NormDir);
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Wmi := Locator.ConnectServer('.', 'root\cimv2');
    Procs := Wmi.ExecQuery(
      'SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process ' +
      'WHERE Name = ''GenshinMulti.App.exe'' OR Name = ''pwsh.exe'' OR Name = ''powershell.exe''');
    Count := Procs.Count;
    for i := 0 to Count - 1 do begin
      try
        Proc := Procs.ItemIndex(i);
        Name := SafeVarToStr(Proc.Name);
        ExePath := SafeVarToStr(Proc.ExecutablePath);
        CmdLine := SafeVarToStr(Proc.CommandLine);
        if PathStartsWithDir(ExePath, NormDir) or (Pos(LowerDir, Lowercase(CmdLine)) > 0) then begin
          Line := '  - ' + Name + ' (PID: ' + SafeVarToStr(Proc.ProcessId) + ')';
          if Result <> '' then
            Result := Result + #13#10;
          Result := Result + Line;
        end;
      except
        Log('Skip process inspection item: ' + GetExceptionMessage);
      end;
    end;
  except
    Log('WMI process check failed: ' + GetExceptionMessage);
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  SelectedDir: String;
begin
  Result := True;
  if CurPageID = wpSelectDir then begin
    SelectedDir := NormalizeWinPath(WizardDirValue);
    if FileExists(SelectedDir + '\out\game-vault\vault.json') or FileExists(SelectedDir + '\unins000.exe') then begin
      if MsgBox(
        '检测到所选目录已存在旧版程序或凭证库：' + #13#10 +
        SelectedDir + #13#10#13#10 +
        '本安装包为 V3.3.7 独立并存版，建议安装到独立目录（例如默认路径 C:\Program Files\FateRail-V3.3.7），再通过配套脚本迁移凭证，从而完整保留原版 V3.3.5。' + #13#10#13#10 +
        '是否仍要继续安装到此目录？（继续不会删除您的凭证与配置；点「否」返回修改目录）',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
      begin
        Result := False;
      end;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Installed, Minor: Cardinal;
  Code: Integer;
  RunningList: String;
  Answer: Integer;
begin
  Result := '';

  // 1. 仅检查目标安装目录 {app} 内是否有运行中的程序；不阻止其他目录并存运行的旧版，绝不强杀进程
  while True do begin
    RunningList := FindRunningProcessesInDir(ExpandConstant('{app}'));
    if RunningList = '' then
      break;
    Answer := MsgBox(
      '检测到目标安装目录中仍有以下程序正在运行：' + #13#10 +
      RunningList + #13#10#13#10 +
      '为避免文件占用或破坏运行状态，安装程序不会强制结束进程。' + #13#10 +
      '请先右键托盘图标手动退出该程序并等待任务结束，然后点击「重试」继续安装，或点击「取消」中止安装。',
      mbError, MB_RETRYCANCEL);
    if Answer <> IDRETRY then begin
      Result := '目标目录仍有程序正在运行，用户已取消安装。';
      exit;
    end;
  end;

  // 2. 检测并按需离线安装 VC++ 2015-2022 x64 运行库
  if RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed', Installed) and
     (Installed = 1) and
     RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Minor', Minor) and
     (Minor >= 40) then
    exit;
  if not IsAdminInstallMode then begin
    Result := '需要 VC++ x64 运行库，请使用默认管理员安装模式。';
    exit;
  end;
  ExtractTemporaryFile('VC_redist.x64.exe');
  if not Exec(ExpandConstant('{tmp}\VC_redist.x64.exe'), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Result := '无法启动 VC++ 运行库安装程序。'
  else if Code = 3010 then
    NeedsRestart := True
  else if (Code <> 0) and (Code <> 1638) then
    Result := 'VC++ 运行库安装失败，错误码 ' + IntToStr(Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  svc, folder, tasks, job, action: Variant;
  i: Integer;
  name, normTarget, normActionPath, actionArgs, regSource: String;
  isDailyMatch, isStartupMatch: Boolean;
begin
  if CurUninstallStep <> usUninstall then
    exit;

  normTarget := NormalizeWinPath(ExpandConstant('{#Exe}'));
  if normTarget = '' then
    exit;

  try
    svc := CreateOleObject('Schedule.Service');
    svc.Connect();
    folder := svc.GetFolder('\');
    tasks := folder.GetTasks(0);
    for i := tasks.Count downto 1 do begin
      try
        job := tasks.Item(i);
        name := SafeVarToStr(job.Name);
        if ((CompareText(name, 'GenshinMulti-Daily') = 0) or (Pos('GenshinMulti-Startup-S-', name) = 1)) and
           (job.Definition.Actions.Count = 1) then
        begin
          action := job.Definition.Actions.Item(1);
          normActionPath := NormalizeWinPath(SafeVarToStr(action.Path));
          actionArgs := Trim(SafeVarToStr(action.Arguments));
          regSource := SafeVarToStr(job.Definition.RegistrationInfo.Source);

          // 严格校验：只有动作执行路径与本次卸载的 {app}\app\GenshinMulti.App.exe 完全一致时才清理，
          // 绝不误删指向其他安装目录（如原版 C:\Program Files\DualGameAssistant）的计划任务！
          if (normActionPath <> '') and (CompareText(normActionPath, normTarget) = 0) then begin
            isDailyMatch := (CompareText(name, 'GenshinMulti-Daily') = 0) and
                            (CompareText(actionArgs, '--run all --scheduled') = 0);
            isStartupMatch := (Pos('GenshinMulti-Startup-S-', name) = 1) and
                              (CompareText(regSource, 'GenshinMulti.App/Startup') = 0) and
                              (CompareText(actionArgs, '--startup-tray') = 0);
            if isDailyMatch or isStartupMatch then begin
              Log('Deleting scheduled task belonging to this install: ' + name + ' -> ' + normActionPath);
              folder.DeleteTask(name, 0);
            end;
          end else begin
            Log('Skipping scheduled task pointing to different install: ' + name + ' -> ' + normActionPath + ' (current uninstall target: ' + normTarget + ')');
          end;
        end;
      except
        Log('Uninstall task check error: ' + GetExceptionMessage);
      end;
    end;
  except
    Log('Uninstall Task Scheduler connect error: ' + GetExceptionMessage);
  end;
end;
