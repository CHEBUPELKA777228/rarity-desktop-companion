# Local speech recognition

The Rarity desktop project already includes the Vosk microphone listener in `listen.py` and the voice-input controls in the app. Install its Python packages into the Python environment configured in **AI and voice settings**:

```powershell
python -m pip install -r Rarity.Desktop/Voice/requirements-stt.txt
```

The app uses `SttModelPath` when set. When it is blank, the listener looks for the Russian Vosk model at `%LOCALAPPDATA%\RarityVoice\vosk-model-small-ru-0.22`. The model is intentionally kept outside this source copy. Set the model folder in the app's settings if it is stored elsewhere.
