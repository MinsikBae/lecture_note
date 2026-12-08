namespace LectureNotes.Core.Reports;

public sealed record ReportBodySection(string Id, string Title, string Instruction);

public sealed record ReportBodyTemplate(string Id, string Title, string Category, string Detail,
    IReadOnlyList<ReportBodySection> Sections, bool IsDefault)
{
    public static IReadOnlyList<ReportBodyTemplate> BuiltIns { get; } = Array.AsReadOnly<ReportBodyTemplate>(
    [
        Make("meeting", "회의·업무 회의록", "목적·안건·토론내용·결정·Q&A·후속 조치 중심", ["핵심 요약", "회사소개", "토론내용", "Q&A", "Wrap-up 및 추후 팔로업"], isDefault: true),
        Make("partnering", "파트너링 보고서", "상대사 관심사·검토 기준·제안·다음 단계 중심", ["핵심 요약", "회사 소개", "관심사와 검토 기준", "제안 및 논의", "Q&A", "후속 조치"], isDefault: true),
        Make("seminar-brief", "세미나·교육 요약", "핵심 흐름과 대표 근거를 압축", ["개요", "세션별 주요 내용", "Q&A", "종합 요약 및 업무 연관성"], isDefault: true),
        Make("seminar", "세미나·교육 Full 요약", "발표 순서·세부 설명·사례·수치 보존", ["개요", "세션별 주요 내용", "Q&A", "종합 요약 및 업무 연관성"], isDefault: true),
        Make("initial-meeting", "초도 미팅", "회사 소개·방문 목적·상대 관심사·협업 접점", ["각 회사 소개와 역량", "방문 목적", "상대 관심사", "협업 접점", "Q&A", "합의 및 후속 조치"]),
        Make("followup-meeting", "2차·후속 미팅", "지난 합의와 진행·미완료 사항을 확인", ["지난 합의", "진행·미완료 사항", "변경사항", "이번 결정", "Q&A", "후속 조치"]),
        Make("sales-discovery", "영업 상담·요구 파악", "고객 문제와 구매 조건을 구조화", ["고객 현황", "문제·요구", "평가기준", "구매절차", "Q&A", "후속 조치"]),
        Make("product-demo", "제품·서비스 데모", "시연 범위와 고객 반응을 구분", ["시연 범위", "사용사례", "고객 반응", "기능·검증 질문", "확인 필요 사항", "후속 조치"]),
        Make("quote-contract", "견적·계약 협의", "제안 범위와 합의 여부를 보존", ["제안 범위", "가격·조건", "합의·미합의", "확인사항", "Q&A", "후속 조치"]),
        Make("customer-onboarding", "고객 온보딩", "도입 준비와 지원 책임을 구조화", ["도입 목적", "역할", "일정", "준비물·지원", "Q&A", "후속 조치"]),
        Make("customer-success", "고객 운영·성공 점검", "활용 현황과 갱신 관련 이슈를 기록", ["활용현황", "성과", "이슈", "지원·갱신", "고객 요청", "후속 조치"]),
        Make("qbr", "분기 사업 검토 QBR", "실적·지표·다음 분기 우선순위를 정리", ["목표 대비 실적", "핵심 지표", "리스크", "지난 분기 교훈", "다음 분기 우선순위", "후속 조치"]),
        Make("weekly-team", "주간 팀 회의", "팀별 진행과 협업 요청을 기록", ["팀별 진행", "장애물", "협업 요청", "결정 사항", "다음주 계획", "후속 조치"]),
        Make("daily-standup", "데일리 스탠드업", "완료·오늘·장애물을 짧게 정리", ["완료한 일", "오늘 할 일", "장애물", "지원 요청", "후속 조치"]),
        Make("project-kickoff", "프로젝트 킥오프", "목표·범위·역할·일정을 확정", ["프로젝트 목표", "범위", "산출물", "역할·일정", "의존성", "후속 조치"]),
        Make("project-checkin", "프로젝트 진행 점검", "마일스톤과 변경·위험을 추적", ["마일스톤", "진행 현황", "변경·위험", "지원 요청", "결정 사항", "후속 조치"]),
        Make("sprint-planning", "스프린트 계획", "목표·우선순위·수용기준을 기록", ["스프린트 목표", "우선순위", "수용기준", "용량·의존성", "결정 사항", "후속 조치"]),
        Make("retrospective", "회고", "잘된 점·문제·개선 실험을 구분", ["잘된 점", "문제", "원인", "개선 실험", "결정 사항", "후속 조치"]),
        Make("brainstorming", "브레인스토밍", "아이디어와 평가·검증을 분리", ["문제", "제안 아이디어", "평가", "추가 검증", "선정·보류", "후속 조치"]),
        Make("decision", "의사결정 회의", "대안 비교와 결정 근거를 남김", ["배경", "대안·비교", "결정·근거", "미결", "Q&A", "후속 조치"]),
        Make("one-on-one", "1:1 미팅", "업무·피드백·지원·개발을 정리", ["목표", "업무·피드백", "어려움", "지원·개발", "합의 사항", "후속 조치"]),
        Make("executive", "경영진 회의", "주요 지표와 경영 결정을 기록", ["주요지표", "핵심 경영 이슈", "자원·위험", "경영 결정", "미결", "후속 조치"]),
        Make("strategy-okr", "전략·OKR 회의", "목표·가정·실행 우선순위를 연결", ["목표·핵심결과", "전략 가정", "실행 우선순위", "지표", "결정 사항", "후속 조치"]),
        Make("board-committee", "이사회·위원회", "상정 안건과 의결·보류를 구분", ["상정안건", "검토자료", "논의", "의결·보류", "추가 확인", "후속 조치"]),
        Make("marketing-strategy", "마케팅 전략", "대상 고객·메시지·채널·성과를 정리", ["대상고객", "메시지", "채널", "지표·예산", "결정 사항", "후속 조치"]),
        Make("campaign-review", "캠페인 성과 점검", "기간·성과·원인·개선을 기록", ["기간·캠페인", "성과지표", "원인", "개선", "결정 사항", "후속 조치"]),
        Make("finance-accounting", "재무·회계 회의", "예산·실적·차이와 확인·승인을 보존", ["대상기간", "예산·실적·차이", "현금·정산·증빙", "확인·승인", "미결", "후속 조치"]),
        Make("research-technology", "연구·기술 검토", "분석 질문·방법·결과·한계를 기록", ["분석질문", "자료·방법", "결과·한계", "추가 검증", "결정 사항", "후속 조치"]),
    ]);

    public static ReportBodyTemplate Resolve(string? id, ReportStyle style) =>
        BuiltIns.FirstOrDefault(x => x.Id == id) ?? BuiltIns[style switch
        {
            ReportStyle.Partnering => 1,
            ReportStyle.SeminarBrief => 2,
            ReportStyle.SeminarFull => 3,
            _ => 0
        }];

    private static ReportBodyTemplate Make(string id, string title, string detail, string[] sections, bool isDefault = false)
    {
        var category = isDefault ? "기본 문서 유형" : id switch
        {
            "initial-meeting" or "followup-meeting" => "비즈니스·파트너링",
            "sales-discovery" or "product-demo" or "quote-contract" or "customer-onboarding" or "customer-success" => "영업·고객",
            "qbr" or "executive" or "strategy-okr" or "board-committee" => "경영·전략",
            "weekly-team" or "daily-standup" or "one-on-one" => "팀 운영",
            "project-kickoff" or "project-checkin" or "sprint-planning" or "retrospective" or "brainstorming" or "decision" => "프로젝트·의사결정",
            "marketing-strategy" or "campaign-review" => "마케팅",
            "finance-accounting" => "재무·회계",
            "research-technology" => "연구·기술",
            _ => "업무 본문 템플릿"
        };
        var instruction = "transcript와 승인된 기본 보고서에 확인된 내용만 기록하고, 없는 사실은 생략하며, 수치·조건·불확실성·주체를 보존" +
            (id switch
            {
                "sales-discovery" or "product-demo" or "customer-success" => "; 관심 표명과 구매·갱신 확약을 구분",
                "quote-contract" => "; 가격·계약 조건은 발언에 명시된 값만 기록하고 합의와 미합의를 분리",
                "board-committee" => "; 의결·보류를 구분하고 법률상 보증이나 승인 사실을 추정하지 않음",
                "finance-accounting" => "; 예산·실적·차이와 증빙 확인 여부를 구분",
                "research-technology" => "; 관찰 결과·해석·추가 검증을 구분하고 인과관계를 추정하지 않음",
                "retrospective" => "; 비난이 아닌 관찰된 문제와 합의된 개선 실험을 구분",
                "decision" => "; 대안·비교 기준·결정 근거·미결 사항을 각각 보존",
                _ => ""
            });
        var outline = sections.Select((section, index) => new ReportBodySection($"{id}-{index + 1}", section, instruction)).ToArray();
        return new(id, title, category, detail, Array.AsReadOnly(outline), isDefault);
    }
}
