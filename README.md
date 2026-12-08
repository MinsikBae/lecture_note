# Lecture Notes (Windows)

강의·세미나·회의를 녹음하고 전사·번역·요약까지 한 번에 정리하는 Windows 11용 데스크톱 앱입니다.  
기존 녹음 파일을 불러오거나 회의 메모를 붙여넣어 보고서를 만들 수도 있습니다.

![Lecture Notes Windows 실행 화면](docs/screenshots/main-window.png)

---

## 다운로드

[Releases](https://github.com/MinsikBae/lecture_note/releases/latest)에서 PC 환경에 맞는 `.exe` 파일을 내려받아 바로 실행하세요. (별도 설치 불필요)

| 환경 | 다운로드 |
| --- | --- |
| 일반 Windows 11 PC (Intel / AMD) | [LectureNotes-win-x64.exe](https://github.com/MinsikBae/lecture_note/releases/latest/download/LectureNotes-win-x64.exe) |
| Windows 11 ARM PC / Apple Silicon Mac VM | [LectureNotes-win-arm64.exe](https://github.com/MinsikBae/lecture_note/releases/latest/download/LectureNotes-win-arm64.exe) |

> 처음 실행할 때 Windows SmartScreen 파란 창이 뜨면 **추가 정보 → 실행**을 누르거나, 파일 우클릭 → **속성 → 차단 해제**를 한 번만 체크하면 이후에는 바로 열립니다.

---

## 주요 기능

- **녹음 & 가져오기**: 마이크, 시스템 오디오(Zoom/Teams/YouTube 등), 동시 녹음 지원. 기존 오디오 파일 가져오기 및 텍스트 붙여넣기 가능
- **무음 감지 & 안전 저장**: 3분 이상 무음이 이어지면 계속 녹음할지 확인 알림이 뜨고, 5분이 지나면 자동으로 일시정지하면서 녹음 파일과 전사 내용을 즉시 디스크에 저장
- **보고서 자동 정리**: `자동 감지 / 회의록 / 세미나` 유형과 `기본 요약 / 상세 요약`을 골라 바로 보고서 생성
- **미리보기 & 노션 템플릿**: 읽기 좋은 미리보기와 Notion에 바로 붙여넣을 수 있는 노션 템플릿(Markdown) 전환 지원, 수정 전 원본으로 되돌리는 `편집 초기화` 제공
- **✨ AI 어시스턴트**: 현재 열려 있는 기록 우측 상단의 `✨ AI` 버튼을 누르면 채팅창이 열리며, 보고서 수정·요약 보강·양식 변경·단어 치환 등록을 대화로 바로 반영
- **치환 사전 (`수정 전 → 수정 후`)**: 자주 틀리는 고유명사나 전문용어를 간단히 등록해 두고 전사·보고서에 자동 반영 (예: `지란명` → `질환명`)
- **내보내기**: `DOCX`, `HTML`, `노션 템플릿(.md + 클립보드 복사)`, `녹음본 저장(.wav)`, `폴더 열기`

---

## 시작하기

1. 왼쪽 아래 **설정**에서 본인 OpenAI API 키를 입력하고 저장합니다. (키는 Windows DPAPI로 현재 사용자 계정에 암호화 저장됩니다.)
2. **+ 새 기록**을 눌러 녹음을 시작하거나, **오디오 가져오기 / 텍스트 붙여넣기**로 자료를 불러옵니다.
3. **최종 보고서** 탭에서 유형(`자동 감지 / 회의록 / 세미나`)과 요약 정도(`기본 요약 / 상세 요약`)를 고른 뒤 **보고서 생성**을 누릅니다.
4. 필요한 부분은 **✨ AI** 채팅으로 다듬고, 아래 버튼으로 **DOCX · HTML · 노션 템플릿 · 녹음본**을 저장합니다.

---

## 저장 경로

- **API 키 / 설정 / 치환 사전**: `%LOCALAPPDATA%\Lecture Notes\`
- **기록 및 녹음 파일**: `문서\Lecture Notes\` *(설정에서 변경 가능)*

---

## 최근 업데이트 (`v1.0.4`)

- **보고서 유형·요약 정도 분리**: `자동 감지 / 회의록 / 세미나` 유형과 `기본 요약 / 상세 요약`을 따로 선택하고 우측 **보고서 생성** 버튼으로 바로 생성할 수 있게 정리했습니다.
- **노션 템플릿 & 편집 초기화**: 보기 전환을 `미리보기 / 노션 템플릿` 2가지로 단순화하고, 하단에 **노션 템플릿(.md 저장 + 클립보드 자동 복사)**과 **편집 초기화**(수정 전 최초 보고서로 되돌리기)를 배치했습니다.
- **녹음본 저장 버튼 추가**: 보고서 하단에서 `DOCX · HTML · 노션 템플릿 · 녹음본 저장 · 폴더 열기`를 바로 실행해 녹음 파일(`.wav`)을 언제든 별도로 보관하거나 다시 들을 수 있습니다.
- **종료(X) 안전 경고**: 녹음 중 창을 닫으려 할 때 *"세션 녹음 중입니다. 정말로 종료하시겠습니까?"* 확인창을 띄워 저장 후 종료를 지원하고, 아무 작업도 안 할 때는 경고 없이 바로 닫힙니다.
- **무음 감지 & 안전 저장**: 3분 이상 무음 시 계속 녹음 확인 알림을 띄우고, 5분 경과 시 자동 일시정지와 동시에 WAV 헤더·아카이브를 디스크에 즉시 저장해 강제 종료 유실을 방지합니다.
- **기본 제목 & 오리지널 아이콘**: 새 기록 기본 제목을 `yyMMdd_` 형식으로 자동 지정하고, `.exe`·작업표시줄·창 타이틀바·사이드바에 Lecture Notes 아이콘을 적용했습니다.

---

## 직접 빌드하기 (개발용)

Windows 11 + .NET 8 SDK 환경에서 실행합니다.

```powershell
git clone https://github.com/MinsikBae/lecture_note.git
cd lecture_note
dotnet build LectureNotes.sln -c Release
dotnet test LectureNotes.sln -c Release --no-build
dotnet run --project src/LectureNotes.App -c Release
```
