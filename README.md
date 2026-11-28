# KoView

Windows x64용 libmpv 플레이어입니다. MSI에는 .NET 10 LTS Desktop 런타임이 포함됩니다.

소스에서 개발용으로 빌드하려면 .NET 10 SDK와 Windows x64용 `libmpv-2.dll`이 필요합니다. 아래 엔진 안내에 따라 DLL을 `engine/libmpv-2.dll`에 넣은 뒤 빌드하세요.

```powershell
dotnet build -c Release
.\bin\Release\net10.0-windows\KoView.exe
```

- 우클릭 설정 메뉴의 **파일 열기**, **Ctrl+O** 또는 파일 드래그로 영상을 엽니다.
- 사진 한 장을 파일 열기로 선택하면 같은 폴더의 지원되는 사진과 동영상이 이름순으로 재생 목록에 표시됩니다.
- 폴더 재생 목록은 30초마다 갱신됩니다. 기존 항목의 순서와 현재 재생 위치를 유지하면서 새 파일은 끝에 추가하고 삭제된 파일은 목록에서 뺍니다. 같은 폴더에서 파일을 끌어 놓아 만든 목록에도 적용됩니다.
- **Ctrl+N**에서 RTSP·HTTP 주소 또는 YouTube 영상·재생목록 링크를 엽니다. 앱 내 YouTube 재생에는 Microsoft Edge WebView2 런타임이 필요합니다.
- **Ctrl+L**에서 재생 목록을 검색하거나 항목을 드래그해 순서를 바꿉니다. 설정 메뉴에서 최근 연 항목과 즐겨찾기를 열고 현재 프레임을 PNG로 저장할 수 있습니다.
- 재생 목록에서 열 수 없는 항목은 경고 표시를 남기고 건너뜁니다. RTSP가 일시적으로 끊기면 최대 세 번 재연결하며 **Esc**로 취소할 수 있습니다.
- KoView를 다시 열면 마지막 로컬 재생 목록과 음량·음소거, 프레임 숨김, 슬라이드 간격 설정을 복원합니다.
- **Space**로 재생과 일시정지를 전환합니다.
- 영상의 왼쪽·오른쪽 가장자리에 마우스를 두면 이전·다음 파일 화살표가 나타납니다. 클릭하면 목록을 순환해 이동합니다.
- 영상이나 플레이어 창을 마우스 오른쪽 버튼으로 클릭하면 설정 메뉴가 열립니다.
- **← / →**를 짧게 눌렀다 떼면 한 프레임 이동 후 멈춥니다. 0.5초 이상 누르면 10초씩 이동하고, 누르고 있는 동안 0.5초마다 반복합니다.
- 창 테두리가 숨겨져 있어도 가장자리나 모서리를 마우스로 끌어 크기를 조절할 수 있습니다. 모서리를 끌면 영상 비율이 유지됩니다.
- 설정 메뉴의 **바탕화면 재생** 또는 **Ctrl+D**로 KoView 창이 있는 모니터의 바탕화면에서 재생합니다. 조작 창에 포커스가 있을 때 단축키를 쓸 수 있으며, **Esc**를 누르거나 해당 모니터가 분리되면 일반 창으로 돌아옵니다.

## 실시간 한국어 자막

오디오 트랙이 있는 로컬 동영상에서 우클릭한 뒤 **자막 → 실시간 한국어 자막 → OpenAI 또는 Claude**를 선택하세요. 현재 선택한 항목을 다시 누르면 자막이 꺼집니다. 파일을 전환해도 기능이 꺼집니다.

- 우클릭 메뉴에서 **자막 도구 설치…**를 선택하세요. KoView가 Windows x64용 FFmpeg, whisper.cpp, Whisper 다국어 모델(합계 약 260 MB)을 다운로드하고 SHA-256을 확인한 뒤 사용자 폴더에 설치합니다. 완료 후 KoView에서 바로 자막을 켤 수 있습니다. [FFmpeg 빌드](https://github.com/GyanD/codexffmpeg/releases/tag/8.1.2) · [whisper.cpp 릴리스](https://github.com/ggml-org/whisper.cpp/releases/tag/v1.8.3) · [다국어 모델](https://huggingface.co/ggerganov/whisper.cpp/blob/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-base.bin)
- 우클릭 메뉴에서 **자막 API 키 설정…**을 열고 사용할 서비스의 API 키를 입력한 뒤 **저장**을 누르세요. 키는 Windows 사용자 계정으로 암호화되며 KoView를 다시 실행해도 유지됩니다. 같은 화면에서 키를 바꾸거나 삭제할 수 있습니다. 키를 바꿀 때 해당 서비스로 자막을 사용하고 있다면 자막을 다시 켜세요. [OpenAI API 키](https://platform.openai.com/api-keys) · [Claude API 키](https://platform.claude.com/settings/keys)

KoView에 저장한 키가 있으면 우선 사용합니다. 저장한 키가 없으면 해당 서비스의 기존 환경 변수(`OPENAI_API_KEY` 또는 `ANTHROPIC_API_KEY`)를 사용합니다.

Whisper는 PC에서 음성을 인식합니다. KoView는 선택한 서비스에 인식된 텍스트만 보내고, 번역된 문장을 기존 타임코드에 맞춰 표시합니다. 인터넷 연결이 필요하며 API 사용량에 따라 요금이 발생할 수 있습니다.

## libmpv 엔진

개발에 사용한 바이너리는 [shinchiro의 Windows x64 빌드](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261111)의 `mpv-dev-x86_64-20261111-git-bcde6b93cc.7z`에서 가져왔습니다. 압축을 풀어 `libmpv-2.dll`을 `engine` 폴더에 넣으면 빌드 출력에 복사됩니다. [DLL 해시 및 엔진 고지](engine/notices/Mpv-Distribution-Notice.txt) · [설치 파일 빌드·배포 절차](Installer/RELEASE.md)
