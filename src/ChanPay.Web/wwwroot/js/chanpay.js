window.chanpay = (() => {
  let qrStream = null;
  let qrVideo = null;
  let pdfUrl = null;
  let qrTimer = null;
  let qrGeneration = 0;

  const stopQr = () => {
    qrGeneration++;
    if (qrTimer) { clearInterval(qrTimer); qrTimer = null; }
    if (qrStream) qrStream.getTracks().forEach(track => track.stop());
    if (qrVideo) qrVideo.srcObject = null;
    qrStream = null;
    qrVideo = null;
  };

  return {
    startQr: async (videoId, reference, version) => {
      stopQr();
      const generation = qrGeneration;
      const cancelled = 'カメラの起動は中止されました。';
      if (!navigator.mediaDevices?.getUserMedia) return 'この端末ではカメラを利用できません。手入力を使ってください。';
      const nativeDetector = 'BarcodeDetector' in window;
      if (!nativeDetector && typeof window.jsQR !== 'function') return 'QR読取機能を開始できません。手入力を使ってください。';
      try {
        const stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: 'environment' } }, audio: false });
        if (generation !== qrGeneration) {
          stream.getTracks().forEach(track => track.stop());
          return cancelled;
        }
        qrStream = stream;
        const video = document.getElementById(videoId);
        if (!video) throw new Error('カメラ表示を準備できません。');
        qrVideo = video;
        video.srcObject = stream;
        await video.play();
        if (generation !== qrGeneration) return cancelled;
        const detector = nativeDetector ? new BarcodeDetector({ formats: ['qr_code'] }) : null;
        const canvas = document.createElement('canvas');
        const context = canvas.getContext('2d', { willReadFrequently: true });
        if (!detector && !context) throw new Error('QR読取用の画像を準備できません。');
        let detecting = false;
        qrTimer = setInterval(async () => {
          if (detecting || generation !== qrGeneration) return;
          detecting = true;
          try {
            let value = null;
            if (detector) {
              const codes = await detector.detect(video);
              if (codes.length) value = codes[0].rawValue;
            } else if (video.readyState >= 2 && video.videoWidth > 0 && video.videoHeight > 0 && context) {
              const scale = Math.min(1, 640 / video.videoWidth);
              canvas.width = Math.max(1, Math.round(video.videoWidth * scale));
              canvas.height = Math.max(1, Math.round(video.videoHeight * scale));
              context.drawImage(video, 0, 0, canvas.width, canvas.height);
              const image = context.getImageData(0, 0, canvas.width, canvas.height);
              value = window.jsQR(image.data, image.width, image.height, { inversionAttempts: 'dontInvert' })?.data ?? null;
            }
            if (generation !== qrGeneration) return;
            if (value) {
              stopQr();
              await reference.invokeMethodAsync('OnQrScanned', value, version);
            }
          } catch (error) {
            if (generation !== qrGeneration) {
              console.error('QR読み取り結果を処理できませんでした。', error);
              return;
            }
            stopQr();
            try {
              await reference.invokeMethodAsync('OnQrFailed', `QRの読み取りに失敗しました。${error.message || ''}`, version);
            } catch (callbackError) {
              console.error('QR読み取りエラーを通知できませんでした。', callbackError);
            }
          } finally {
            detecting = false;
          }
        }, 400);
        return null;
      } catch (error) {
        if (generation !== qrGeneration) return cancelled;
        stopQr();
        return error?.name === 'NotAllowedError' ? 'カメラの利用が許可されませんでした。手入力を使ってください。' : `カメラを開始できませんでした。${error.message || ''}`;
      }
    },
    stopQr,
    playSuccess: async () => {
      if (!('speechSynthesis' in window) || !('SpeechSynthesisUtterance' in window)) return 'このブラウザーでは「チャンペイ！」の音声を再生できません。';
      return await new Promise(resolve => {
        const utterance = new SpeechSynthesisUtterance('チャンペイ！');
        utterance.lang = 'ja-JP'; utterance.rate = 0.95;
        utterance.onend = () => resolve(null);
        utterance.onerror = event => resolve(`音声を再生できませんでした。${event.error || ''}`);
        window.speechSynthesis.cancel();
        window.speechSynthesis.speak(utterance);
      });
    },
    showPdf: (base64, iframeId) => {
      try {
        const bytes = Uint8Array.from(atob(base64), c => c.charCodeAt(0));
        if (pdfUrl) URL.revokeObjectURL(pdfUrl);
        pdfUrl = URL.createObjectURL(new Blob([bytes], { type: 'application/pdf' }));
        const frame = document.getElementById(iframeId);
        if (!frame) throw new Error('PDF表示領域を準備できません。');
        frame.src = pdfUrl;
        return null;
      } catch (error) { return `PDFを表示できませんでした。${error.message || ''}`; }
    },
    clearPdf: (iframeId) => {
      const frame = document.getElementById(iframeId); if (frame) frame.src = 'about:blank';
      if (pdfUrl) { URL.revokeObjectURL(pdfUrl); pdfUrl = null; }
    }
  };
})();
