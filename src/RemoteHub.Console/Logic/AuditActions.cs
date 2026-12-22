namespace RemoteHub.Console.Logic;

/// <param name="Code">What the server filters by: one action, "x.*" for a whole category, "" for everything.</param>
public sealed record AuditActionItem(string Code, string Name);

/// <summary>Korean names of the server's audit action codes, for the audit list and its filter.</summary>
public static class AuditActions
{
    public static IReadOnlyList<AuditActionItem> Choices { get; } =
    [
        new("", "전체"),
        new("auth.*", "로그인 - 전체"),
        new("auth.login", "로그인"),
        new("auth.login_failed", "로그인 실패"),
        new("auth.locked", "로그인 잠김"),
        new("auth.logout", "로그아웃"),
        new("auth.password_change", "내 비밀번호 변경"),
        new("session.*", "원격 접속 - 전체"),
        new("session.start", "원격 접속 시작"),
        new("session.end", "원격 접속 종료"),
        new("session.mode_change", "제어/보기 전환"),
        new("session.takeover", "제어권 가져오기"),
        new("session.monitor_switch", "모니터 전환"),
        new("file.*", "파일 - 전체"),
        new("file.job_start", "파일 전송 시작"),
        new("file.job_end", "파일 전송 종료"),
        new("file.upload", "파일 업로드"),
        new("file.download", "파일 다운로드"),
        new("file.complete", "파일 전송 완료"),
        new("file.op", "파일 작업(삭제·이름 변경 등)"),
        new("terminal.*", "터미널 - 전체"),
        new("terminal.open", "터미널 열기"),
        new("terminal.input", "터미널 명령 입력"),
        new("device.*", "PC - 전체"),
        new("device.enroll", "PC 등록"),
        new("device.enroll_failed", "PC 등록 실패"),
        new("device.revoke", "PC 인증 폐기"),
        new("device.power", "PC 전원(재부팅·종료)"),
        new("device.sas", "Ctrl+Alt+Del 전송"),
        new("device.conflict", "PC 복제 의심"),
        new("device.hwid_missing", "PC 식별값 없음"),
        new("device.update_failed", "PC 업데이트 실패"),
        new("admin.*", "관리 - 전체"),
        new("admin.customer.create", "그룹 추가"),
        new("admin.customer.update", "그룹 이름 변경"),
        new("admin.customer.delete", "그룹 삭제"),
        new("admin.device.update", "PC 이름·그룹 변경"),
        new("admin.device.delete", "PC 삭제"),
        new("admin.device.reset_hardware", "PC 하드웨어 초기화"),
        new("admin.enroll_code.create", "등록 코드 발급"),
        new("admin.enroll_code.delete", "등록 코드 삭제"),
        new("admin.user.create", "계정 생성"),
        new("admin.user.update", "계정 역할·사용 변경"),
        new("admin.user.permissions", "계정 권한 변경"),
        new("admin.user.reset_password", "계정 비밀번호 초기화"),
        new("admin.user.unlock", "계정 잠금 해제"),
        new("admin.release.create", "릴리스 업로드"),
        new("admin.release.update", "릴리스 배포 대상 변경"),
        new("admin.settings.update", "설정 변경"),
    ];

    private static readonly Dictionary<string, string> Names = Choices.ToDictionary(c => c.Code, c => c.Name);

    /// <summary>A code without a name (newer server) is shown as it is.</summary>
    public static string Label(string code) => Names.GetValueOrDefault(code, code);
}
