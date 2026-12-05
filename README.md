# DELTA mini

DELTA MINI는 Windows에서 Inkling-2-Mini 모델을 실행하는 WPF 앱입니다. 데스크톱 채팅, 로컬 웹 채팅, OpenAI 호환 API를 한 서버에서 제공합니다.

## 실행

[GitHub Releases](https://github.com/LEPTONNW/DELTA_mini/releases/latest)에서 `DELTA-MINI-win-x64.zip`을 내려받아 압축을 풀고 `DELTA_mini.exe`를 실행합니다. ZIP에는 Strata, CUDA 실행용 DLL, Python, .NET Desktop Runtime이 포함됩니다. NVIDIA 드라이버가 설치된 Windows에서 배포 폴더 전체를 그대로 사용합니다.

1. 왼쪽 `ENGINE`에 `내장 준비 완료`가 표시되는지 확인합니다.
2. **모델 선택**에서 모델을 고르고 **서버 시작**을 누릅니다.
3. 필요한 모델 파일이 빠져 있으면 다운로드 창에서 **다운로드**를 누릅니다. 다운로드와 검증이 끝나면 서버 시작을 이어갑니다.

자체 포함 배포본은 앱 시작 시 GitHub의 최신 정식 릴리스를 확인합니다. 새 버전이 있으면 **업데이트** 또는 **나중에**를 선택할 수 있습니다. 업데이트를 선택하면 ZIP을 내려받아 SHA-256을 검증하고, 서빙을 종료한 뒤 앱을 교체하고 다시 실행합니다. `models` 폴더는 유지되며 교체된 파일은 앱 폴더 안 `.delta-mini-update`의 해당 작업 `previous`에 보관됩니다.

v0.1.2 이하에서 v0.1.2.1로 올릴 때는 ZIP을 한 번 직접 내려받습니다. 네 자리 릴리스 태그는 v0.1.2.1부터 자동으로 확인할 수 있습니다.

## 지원 환경

- Windows x64, AVX2를 지원하는 CPU
- 시스템 RAM 최소 16 GB, 권장 32 GB 이상
- GPU VRAM 최소 4 GB
- NVIDIA 드라이버 580.65 이상
- RTX 2060 SUPER, RTX 2080 Ti, RTX 3050 데스크톱·Laptop, RTX 3060 Laptop, RTX 3070 데스크톱·Laptop, RTX 3080, RTX 3090, RTX 4060 데스크톱·Laptop, GeForce RTX 50 시리즈 데스크톱·Laptop

서빙에 필요한 메모리는 선택한 모델, 문맥 길이, 가용 VRAM에 따라 달라집니다. VRAM **자동 안정** 옆에서 GPU를 선택할 수 있습니다. **GPU 자동 선택**은 시작 시 가용 VRAM이 가장 큰 지원 GPU를 사용합니다.

GeForce RTX 50 시리즈에서는 Inkling의 Blackwell 최적화와 CUDA 그래프 PDL을 자동으로 켭니다. Strata가 GPU별 최적화 설정을 선택하며, 전용 설정이 없는 GPU에서는 지원되는 그래프에서 PDL을 사용합니다.

## Hugging Face 자동 다운로드

| 모델 목록 | 배포 형식과 출처 |
| --- | --- |
| Inkling-2-Mini-IQ2 | IQ2_S Strata · [GSQ-RCO Heretic ARA](https://huggingface.co/RoundRobin237/Inkling-2-Mini-GSQ-RCO-Heretic-ARA) |
| Inkling-2-Mini-IQ3 | IQ3_S Strata · [GSQ-RCO Heretic ARA](https://huggingface.co/RoundRobin237/Inkling-2-Mini-GSQ-RCO-Heretic-ARA) |
| Inkling-2-Mini-SQ10 | SQ-10 Strata · [SQ-10/15/20 Heretic ARA](https://huggingface.co/RoundRobin237/Inkling-2-Mini-SQ-10-15-20-Heretic-ARA) |
| Inkling-2-Mini-SQ15 | SQ-15 Strata · [SQ-10/15/20 Heretic ARA](https://huggingface.co/RoundRobin237/Inkling-2-Mini-SQ-10-15-20-Heretic-ARA) |
| Inkling-2-Mini-SQ20 | SQ-20 Strata · [SQ-10/15/20 Heretic ARA](https://huggingface.co/RoundRobin237/Inkling-2-Mini-SQ-10-15-20-Heretic-ARA) |

처음에는 실행 파일 옆 `models` 폴더가 비어 있습니다. 선택한 본 모델과 공용 [Vision v2](https://huggingface.co/strata-engine/Inkling-2-Mini-Strata)를 필요할 때 받습니다. [DFlash2](https://huggingface.co/strata-engine/Inkling-2-Mini-DFlash2)는 해당 모드를 선택했을 때 받습니다. 창에서 파일별 진행률을 확인할 수 있습니다. 중단한 다운로드는 이어받을 수 있으며, 받은 파일은 SHA-256을 검증한 뒤 사용합니다.

보유한 Inkling-2-Mini GGUF 또는 Strata 모델은 **수동 지정**으로 등록할 수 있습니다. 파일 헤더로 내장 초안과 비전을 감지하며 별도 MTP·DFlash2·비전 파일을 직접 지정할 수도 있습니다. 파일과 모델의 조건은 각각의 배포 페이지에서 확인할 수 있습니다.

**추측 디코딩** 메뉴에는 선택한 모델에서 사용할 수 있는 모드가 표시됩니다. SQ10·SQ15·SQ20은 **DFlash2**, **D-Spark**, **꺼짐**을 지원하고, 기본 IQ2·IQ3은 **DFlash2**와 **꺼짐**을 지원합니다. D-Spark는 SQ 모델에 내장된 초안기를 사용합니다. DFlash2의 GPU 배치는 Strata가 가용 VRAM을 보고 결정합니다.

VRAM 10GB 이하 GPU를 직접 선택하거나, GPU 자동 선택에서 서빙 가능한 GPU가 모두 10GB 이하이면 추측 디코딩을 기본으로 **꺼짐**에 둡니다. 필요하면 메뉴에서 초안기를 직접 선택할 수 있습니다.

서빙에 실제로 선택된 GPU의 총 VRAM이 11GiB 이하면 모든 모델에 **K4V4**(K·V 모두 INT4)를 적용합니다. 11GiB를 초과하면 **K8V4**(K INT8, V INT4)를 사용합니다. 시작 시 **DATA STREAM**에서 적용된 형식을 확인할 수 있습니다.

## 로컬 홈페이지와 OpenAI 호환 API

| 사용처 | 기본 주소 |
| --- | --- |
| 로컬 웹 채팅 · **브라우저 열기** | `http://127.0.0.1:18090/` |
| OpenAI 호환 API 기본 URL | `http://127.0.0.1:18080/v1` |
| 18080 포트가 사용 중일 때 API 기본 URL | `http://127.0.0.1:18090/v1` |

API와 웹 채팅은 같은 모델, 요청 대기열, 문맥 캐시를 사용합니다. 서버는 이 PC의 루프백 주소에서 실행됩니다. `GET /v1/models`에서 모델 ID를 조회하고 `POST /v1/chat/completions`로 대화할 수 있습니다. 채팅 완성 API는 일반 응답과 스트리밍을 지원합니다.

```powershell
$base = 'http://127.0.0.1:18080/v1'
$model = (Invoke-RestMethod "$base/models").data[0].id
$body = @{
    model = $model
    messages = @(@{ role = 'user'; content = 'Hello, DELTA MINI!' })
} | ConvertTo-Json -Depth 4
Invoke-RestMethod "$base/chat/completions" -Method Post -ContentType 'application/json' -Body $body
```

**Hermes 등록**은 서빙 중인 모델을 Windows용 Hermes에 `DELTA MINI` 커스텀 엔드포인트로 저장합니다. Hermes의 `hermes model` 메뉴에서 선택할 수 있습니다. Hermes가 설치되지 않은 PC에서는 [공식 설치 페이지](https://hermes-agent.nousresearch.com/)를 엽니다.

## Strata 내장과 캐시 재사용

배포 ZIP은 [Strata v0.2.23](https://github.com/Niko1221/Strata/releases/tag/v0.2.23)의 기본 엔진·Control 0.1.70과, DELTA MINI의 수정 사항을 적용한 Inkling 0.1.71 엔진을 함께 제공합니다. 앱과 엔진을 같은 버전 조합으로 배포하면 사용자가 별도로 Strata를 설치하거나 수정 엔진을 빌드할 필요가 없습니다.

[LMCache](https://github.com/lmcache/lmcache)의 KV 캐시 오프로딩과 접두사 재사용 방식을 참고해 Inkling 엔진에 [RAM 캐시 패치](InklingRamCache.patch)를 구현했습니다. 메인 대화의 슬롯을 짧은 별도 요청이 사용하기 전에 대화 하나의 상태를 시스템 RAM에 저장합니다. 같은 토큰 접두사가 다시 들어오면 KV와 ShortConv 상태를 복원해 이미 읽은 토큰의 프리필을 줄입니다. 패치는 Strata 엔진에서 직접 동작합니다. 캐시 활성화는 **DATA STREAM**, 저장·복원 시간은 `engine.log`에서 확인할 수 있습니다.

프리필 블록은 기본 1,512토큰을 요청하며 VRAM에 따라 1,024 또는 4,096토큰을 요청합니다. 실제 블록은 **DATA STREAM**에 표시됩니다. 서빙 설정은 256K(262,144토큰) 문맥과 동시 요청 한 개입니다.

## 데스크톱 채팅

서버가 준비되면 DELTA mini의 **CHAT**에서 메시지를 보내고 이어서 대화할 수 있습니다. **생각 수준**은 끄기, 낮음, 중간, 최대를 지원하며 기본값은 낮음입니다. 모델의 추론 내용은 답변 위의 **생각 과정**에서 펼쳐 볼 수 있습니다.

답변 중에 보낸 메시지는 입력창 위의 **메시지 대기열**에 추가되고, 각 요청을 보낼 때 선택한 생각 수준으로 순서대로 처리됩니다. 응답을 중지했거나 오류가 생겼다면 대기열에서 메시지를 제거하거나 재개할 수 있습니다. Markdown 코드 펜스 안의 소스는 생성 중에도 별도의 코드 블록으로 표시됩니다.

**문맥 사용량**은 Strata가 계산한 입력 토큰 수를 표시합니다. 다음 요청이 240K(245,760토큰)에 도달하면 이전 대화를 요약하고 최근 대화와 함께 다시 프리필합니다. **수동 요약**은 같은 압축을 바로 실행합니다. 채팅창에는 전체 대화가 표시됩니다. **서버 중지**를 누르거나 앱을 닫으면 DELTA MINI에서 시작한 서버가 종료됩니다.

## 소스에서 빌드

.NET 9 SDK를 사용합니다. `Prepare-Strata.ps1`은 고정된 공식 런타임을 받아 SHA-256을 확인하고 `Engine\Strata\v0.2.23`에 배치합니다.

```powershell
.\Prepare-Strata.ps1
```

11GiB 이하 GPU를 지원하는 배포본에는 수정 엔진이 필요합니다. [원본 Strata 저장소](https://github.com/Niko1221/Strata)를 복제한 뒤 다음 명령을 실행합니다. 스크립트가 고정 커밋 `8db8753d5585`에 RAM 캐시와 [K4V4 패치](InklingK4V4.patch)를 적용합니다. 이 단계에는 Visual Studio C++ 빌드 도구와 CUDA 13 Toolkit이 필요합니다.

```powershell
.\Build-InklingRamCache.ps1 -StrataSource '<Strata 체크아웃 경로>' -CudaToolkit '<CUDA 13 Toolkit 경로>'
```

```powershell
dotnet publish .\DELTA_mini.csproj -c Release -r win-x64 --self-contained true
```

업데이트 배포 시 `DELTA_mini.csproj`의 `Version`과 GitHub 릴리스 태그를 맞춥니다. 태그 형식은 `vX.Y.Z` 또는 `vX.Y.Z.W`를 지원합니다. 자체 포함 배포 폴더를 `DELTA-mini/`라는 최상위 디렉터리로 담은 `DELTA-MINI-win-x64.zip`을 정식 릴리스의 에셋으로 첨부합니다. 앱은 GitHub가 제공하는 ZIP의 SHA-256으로 다운로드를 검증합니다.

## 라이선스와 출처

Strata의 라이선스는 [MIT](LICENSE-Strata.txt)입니다. 배포 ZIP에도 같은 고지를 포함합니다. 함께 제공하는 NVIDIA CUDA 라이브러리에는 [CUDA Toolkit 13.0 라이선스](https://docs.nvidia.com/cuda/archive/13.0.0/eula/index.html)가 적용됩니다. Python과 번들 의존성의 고지는 `Engine\Strata\v0.2.23\control\python`과 각 패키지에 들어 있습니다.
