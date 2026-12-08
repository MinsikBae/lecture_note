# Lecture Notes for Windows

Windows 11에서 강의, 세미나, 회의를 녹음하고 전사·번역한 뒤 편집 가능한 보고서로 정리하는 한국어 데스크톱 앱입니다. 녹음 파일을 가져오거나 이미 작성한 회의록을 붙여넣어 시작할 수도 있습니다.

## 다운로드

[최신 GitHub 릴리스](https://github.com/MinsikBae/lecture_note/releases/latest)에서 Windows 장치에 맞는 실행 파일을 받으세요. Windows **설정 → 시스템 → 정보 → 시스템 종류**에서 아키텍처를 확인할 수 있습니다.

| Windows 환경 | 실행 파일 |
| --- | --- |
| Intel·AMD Windows 11 PC | [LectureNotes-win-x64.exe](https://github.com/MinsikBae/lecture_note/releases/latest/download/LectureNotes-win-x64.exe) |
| Windows 11 ARM PC 또는 Apple Silicon Mac의 Windows 11 ARM 가상 머신 | [LectureNotes-win-arm64.exe](https://github.com/MinsikBae/lecture_note/releases/latest/download/LectureNotes-win-arm64.exe) |

다운로드한 EXE를 두 번 클릭하면 실행됩니다. .NET 런타임이 포함되어 있습니다. 포터블 ZIP도 최신 릴리스의 **Assets**에서 받을 수 있습니다.

## 주요 기능

- macOS 스타일의 연회색 사이드바, 흰색 작업 영역, 인디고 버튼과 탭으로 녹음과 보고서를 한곳에서 관리합니다.
- 기록 오른쪽 위의 **✨ AI**를 누르면 현재 기록의 전사·번역·보고서를 바탕으로 답하는 채팅창이 열립니다. 요약 보강, 파트너링 양식 변경, 액션 아이템 보강, 치환 등록을 바로 요청할 수 있습니다. 다른 기록을 열면 대화가 초기화됩니다.
- **치환 사전**에 `수정 전 → 수정 후` 형식으로 표기를 등록하고 현재 기록에 적용할 수 있습니다. 사전은 JSON 가져오기와 내보내기를 지원합니다.
- 기본 설정에서 **5분 무음 자동 일시정지**가 켜져 있습니다. 무음 임계값은 설정에서 조절할 수 있습니다.
- 저자원 설계로 오디오 레벨과 시간을 최대 초당 4회 갱신합니다. 녹음과 재생이 멈추면 UI 타이머도 멈춥니다.
- 마이크·시스템 오디오 녹음, 오디오 가져오기, 원문 검색, 전체 재전사, 번역, 중간 보고서와 최종 보고서를 지원합니다.

## 빠른 시작

1. **설정**에서 OpenAI API 키를 입력하고 **API 키 저장**을 누릅니다. **연결 테스트**로 모델 접근 권한을 확인합니다. 키 없이도 로컬 녹음과 텍스트 편집을 사용할 수 있습니다.
2. **+ 새 기록**에서 제목, 오디오 입력, 원본·번역 언어를 지정합니다. **녹음 → 정지**로 WAV와 전사 기록을 저장합니다. 기존 자료는 **오디오 가져오기** 또는 **텍스트 붙여넣기**로 열 수 있습니다.
3. **최종 보고서**에서 자동 감지, 회의록, 파트너링, 세미나 요약 또는 세미나 전체를 선택하고 **보고서 생성**을 누릅니다. **✨ AI**에서 보고서를 보강하거나 마크다운·구조화 편집에서 직접 다듬을 수 있습니다.
4. 이전 보고서는 **수정 이력 → 복원**으로 불러올 수 있습니다. **DOCX**, **HTML**, **Markdown**으로 내보낼 수 있으며, 회의록·파트너링·세미나용 Word 템플릿은 **설정**에서 지정합니다.

## 저장 위치와 API 사용

API 키는 현재 Windows 계정의 DPAPI로 암호화되어 `%LOCALAPPDATA%\Lecture Notes\credentials.dat`에 저장됩니다. 설정과 치환 사전은 같은 앱 데이터 폴더에 저장됩니다. 기록의 기본 위치는 Windows **문서 → Lecture Notes**이며 설정에서 바꿀 수 있습니다.

전사, 번역, 보고서 생성 및 AI 채팅을 실행하면 기능에 필요한 오디오와 텍스트가 OpenAI API로 전송됩니다. AI 채팅은 현재 선택한 기록과 그 채팅의 대화만 사용합니다. 로컬 녹음만 하려면 API 키가 저장되어 있지 않은 상태에서 녹음하세요.

## 소스에서 빌드

Windows 11과 .NET 8 SDK가 필요합니다. 저장소를 내려받아 PowerShell에서 실행합니다.

```powershell
git clone https://github.com/MinsikBae/lecture_note.git
cd lecture_note
dotnet build LectureNotes.sln -c Release --warnaserror
dotnet test LectureNotes.sln -c Release --no-build
dotnet run --project src/LectureNotes.App -c Release
```

단일 EXE를 만들려면 다음 명령을 실행합니다. ARM64용은 `win-x64`를 `win-arm64`로 변경합니다.

```powershell
dotnet publish src/LectureNotes.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o artifacts/win-x64
```

GitHub Actions는 `windows-2025`에서 솔루션을 빌드하고 테스트합니다. `main`에 푸시하면 두 아키텍처의 EXE와 ZIP이 워크플로 아티팩트로 올라갑니다. `v*` 버전 태그 또는 수동 실행은 해당 파일을 GitHub Release에도 첨부합니다.
