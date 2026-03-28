"""First-run setup wizard for hardware detection and model selection.

Shows system capabilities and lets users select/download appropriate models.
"""

import sys
import threading
import urllib.request
import json as _json
from pathlib import Path
from typing import Optional, Callable
from PyQt6.QtWidgets import (
    QDialog, QVBoxLayout, QHBoxLayout, QLabel, QPushButton,
    QProgressBar, QFrame, QScrollArea, QWidget, QRadioButton,
    QButtonGroup, QApplication, QStackedWidget, QLineEdit
)
from PyQt6.QtCore import Qt, QThread, pyqtSignal, QTimer
from PyQt6.QtGui import QFont, QPixmap, QIcon

# Import model management
from core.models.gpu_detector import get_gpu_detector, SystemTier
from core.models.model_manager import get_model_manager, ModelStatus
from core.models.types import ModelDefinition, SystemCapabilities


# Styling constants
COLORS = {
    "bg": "#1a1a1a",
    "card": "#252525",
    "card_selected": "#2d3748",
    "text": "#f5f5f5",
    "text_secondary": "#a0a0a0",
    "accent": "#0a84ff",
    "success": "#34c759",
    "warning": "#ff9f0a",
    "error": "#ff453a",
    "border": "rgba(255, 255, 255, 0.1)",
}


class DownloadWorker(QThread):
    """Background worker for model downloads."""
    progress = pyqtSignal(int, int)  # downloaded, total
    completed = pyqtSignal(bool, str)  # success, message

    def __init__(self, model_manager, model_id: str):
        super().__init__()
        self.model_manager = model_manager
        self.model_id = model_id
        self._cancelled = False

    def run(self):
        """Download the model."""
        try:
            def on_progress(downloaded, total):
                if not self._cancelled:
                    self.progress.emit(downloaded, total)

            def on_complete(success, message):
                pass  # We'll emit from here instead

            self.model_manager.download_model(
                self.model_id,
                progress_callback=on_progress,
                complete_callback=on_complete
            )

            # Wait for download to complete
            import time
            while True:
                if self._cancelled:
                    self.completed.emit(False, "Download cancelled")
                    return

                status = self.model_manager.get_model_status(self.model_id)
                if status == ModelStatus.INSTALLED:
                    self.completed.emit(True, "Download complete")
                    return
                elif status != ModelStatus.DOWNLOADING:
                    self.completed.emit(False, "Download failed")
                    return

                time.sleep(0.5)

        except Exception as e:
            self.completed.emit(False, str(e))

    def cancel(self):
        """Cancel the download."""
        self._cancelled = True
        self.model_manager.cancel_download(self.model_id)


class ModelCard(QFrame):
    """A card displaying a model option."""

    selected = pyqtSignal(str)  # model_id

    def __init__(self, model: ModelDefinition, capabilities: SystemCapabilities,
                 is_recommended: bool = False, parent=None):
        super().__init__(parent)
        self.model = model
        self.model_id = model.id
        self.is_recommended = is_recommended

        # Check compatibility
        manager = get_model_manager()
        self.is_compatible, self.compat_reason = manager.check_compatibility(model)

        self._setup_ui(capabilities)

    def _setup_ui(self, capabilities: SystemCapabilities):
        """Setup the card UI."""
        self.setObjectName("modelCard")
        self.setCursor(Qt.CursorShape.PointingHandCursor)

        # Base styling
        border_color = COLORS["accent"] if self.is_recommended else COLORS["border"]
        bg_color = COLORS["card"]

        self.setStyleSheet(f"""
            QFrame#modelCard {{
                background-color: {bg_color};
                border: 2px solid {border_color};
                border-radius: 12px;
                padding: 16px;
            }}
            QFrame#modelCard:hover {{
                background-color: {COLORS["card_selected"]};
            }}
        """)

        layout = QVBoxLayout(self)
        layout.setSpacing(8)

        # Header row
        header = QHBoxLayout()

        # Radio button
        self.radio = QRadioButton()
        self.radio.setEnabled(self.is_compatible)
        self.radio.toggled.connect(self._on_toggled)
        header.addWidget(self.radio)

        # Model name
        name_label = QLabel(self.model.name)
        name_label.setStyleSheet(f"""
            color: {COLORS["text"]};
            font-size: 16px;
            font-weight: bold;
        """)
        header.addWidget(name_label)

        # Recommended badge
        if self.is_recommended:
            badge = QLabel("Recommended")
            badge.setStyleSheet(f"""
                background-color: {COLORS["accent"]};
                color: white;
                font-size: 11px;
                font-weight: bold;
                padding: 2px 8px;
                border-radius: 4px;
            """)
            header.addWidget(badge)

        header.addStretch()

        # Size label
        size_mb = self.model.size_bytes / (1024 * 1024)
        if size_mb > 1024:
            size_str = f"{size_mb / 1024:.1f} GB"
        else:
            size_str = f"{size_mb:.0f} MB"
        size_label = QLabel(size_str)
        size_label.setStyleSheet(f"color: {COLORS['text_secondary']}; font-size: 13px;")
        header.addWidget(size_label)

        layout.addLayout(header)

        # Description
        desc_label = QLabel(self.model.description)
        desc_label.setWordWrap(True)
        desc_label.setStyleSheet(f"color: {COLORS['text_secondary']}; font-size: 13px;")
        layout.addWidget(desc_label)

        # Requirements/compatibility row
        req_layout = QHBoxLayout()

        # Requirements
        reqs = []
        if self.model.requirements.gpu_required:
            reqs.append(f"GPU required ({self.model.requirements.min_vram_gb}GB+ VRAM)")
        else:
            reqs.append("CPU compatible")
        reqs.append(f"{self.model.requirements.min_ram_gb}GB+ RAM")

        req_label = QLabel(" | ".join(reqs))
        req_label.setStyleSheet(f"color: {COLORS['text_secondary']}; font-size: 12px;")
        req_layout.addWidget(req_label)

        req_layout.addStretch()

        # Compatibility status
        if self.is_compatible:
            status_label = QLabel("Compatible")
            status_label.setStyleSheet(f"color: {COLORS['success']}; font-size: 12px; font-weight: bold;")
        else:
            status_label = QLabel(self.compat_reason or "Not compatible")
            status_label.setStyleSheet(f"color: {COLORS['error']}; font-size: 12px;")
        req_layout.addWidget(status_label)

        layout.addLayout(req_layout)

    def _on_toggled(self, checked: bool):
        """Handle radio button toggle."""
        if checked:
            self.selected.emit(self.model_id)

    def mousePressEvent(self, event):
        """Handle click on card."""
        if self.is_compatible:
            self.radio.setChecked(True)
        super().mousePressEvent(event)

    def set_selected(self, selected: bool):
        """Set selection state."""
        self.radio.setChecked(selected)


class FirstRunSetupDialog(QDialog):
    """First-run setup dialog for model selection."""

    setup_complete = pyqtSignal(str)  # selected model_id

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowTitle("Whisper Desk Setup")
        self.setModal(True)
        self.setMinimumSize(700, 600)
        self.resize(750, 650)

        # Remove window frame for custom styling
        self.setWindowFlags(Qt.WindowType.Dialog | Qt.WindowType.FramelessWindowHint)
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground)

        # State
        self.model_manager = get_model_manager()
        self.gpu_detector = get_gpu_detector()
        self.selected_model_id: Optional[str] = None
        self.download_worker: Optional[DownloadWorker] = None
        self.model_cards: dict[str, ModelCard] = {}

        # Detect system
        self.capabilities = self.gpu_detector.detect()
        self.recommended_model = self.gpu_detector.get_recommended_model()

        self._setup_ui()

    def _setup_ui(self):
        """Setup the dialog UI."""
        # Main container with styling
        container = QFrame(self)
        container.setObjectName("setupContainer")
        container.setStyleSheet(f"""
            QFrame#setupContainer {{
                background-color: {COLORS["bg"]};
                border-radius: 16px;
                border: 1px solid {COLORS["border"]};
            }}
        """)

        main_layout = QVBoxLayout(self)
        main_layout.setContentsMargins(0, 0, 0, 0)
        main_layout.addWidget(container)

        outer_layout = QVBoxLayout(container)
        outer_layout.setContentsMargins(0, 0, 0, 0)
        outer_layout.setSpacing(0)

        # Stacked widget: page 0 = model selection, page 1 = voice intelligence
        self.stack = QStackedWidget()
        outer_layout.addWidget(self.stack)

        # --- Page 0: Model selection ---
        model_page = QWidget()
        layout = QVBoxLayout(model_page)
        layout.setContentsMargins(32, 32, 32, 32)
        layout.setSpacing(24)

        # Header
        header_layout = QHBoxLayout()

        # Logo
        logo_path = self._get_logo_path()
        if logo_path and logo_path.exists():
            logo_label = QLabel()
            pixmap = QPixmap(str(logo_path)).scaled(
                48, 48,
                Qt.AspectRatioMode.KeepAspectRatio,
                Qt.TransformationMode.SmoothTransformation
            )
            logo_label.setPixmap(pixmap)
            header_layout.addWidget(logo_label)

        # Title
        title = QLabel("Welcome to Whisper Desk")
        title.setStyleSheet(f"""
            color: {COLORS["text"]};
            font-size: 24px;
            font-weight: bold;
        """)
        header_layout.addWidget(title)
        header_layout.addStretch()

        # Close button
        close_btn = QPushButton("×")
        close_btn.setFixedSize(32, 32)
        close_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        close_btn.setStyleSheet(f"""
            QPushButton {{
                background-color: transparent;
                color: {COLORS["text_secondary"]};
                font-size: 20px;
                border: none;
                border-radius: 16px;
            }}
            QPushButton:hover {{
                background-color: rgba(255, 255, 255, 0.1);
                color: {COLORS["text"]};
            }}
        """)
        close_btn.clicked.connect(self._on_skip)
        header_layout.addWidget(close_btn)

        layout.addLayout(header_layout)

        # System info card
        self._add_system_info(layout)

        # Model selection
        model_label = QLabel("Select a transcription model:")
        model_label.setStyleSheet(f"color: {COLORS['text']}; font-size: 16px; font-weight: bold;")
        layout.addWidget(model_label)

        # Scrollable model list
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        scroll.setStyleSheet(f"""
            QScrollArea {{
                background-color: transparent;
                border: none;
            }}
            QScrollBar:vertical {{
                background-color: {COLORS["bg"]};
                width: 8px;
                border-radius: 4px;
            }}
            QScrollBar::handle:vertical {{
                background-color: {COLORS["border"]};
                border-radius: 4px;
                min-height: 20px;
            }}
            QScrollBar::handle:vertical:hover {{
                background-color: {COLORS["text_secondary"]};
            }}
        """)

        scroll_content = QWidget()
        scroll_layout = QVBoxLayout(scroll_content)
        scroll_layout.setSpacing(12)
        scroll_layout.setContentsMargins(0, 0, 8, 0)

        # Add model cards
        self.button_group = QButtonGroup(self)
        inventory = self.model_manager.get_inventory()

        # Find installed model or recommended model for auto-selection
        installed_model_id = None
        for model, status in inventory:
            if status == ModelStatus.INSTALLED:
                installed_model_id = model.id
                break

        auto_select_id = installed_model_id or self.recommended_model

        # Sort: recommended first, then by compatibility, then by size
        def sort_key(item):
            model, status = item
            is_rec = model.id == self.recommended_model
            compat, _ = self.model_manager.check_compatibility(model)
            return (not is_rec, not compat, model.size_bytes)

        for model, status in sorted(inventory, key=sort_key):
            is_recommended = model.id == self.recommended_model
            card = ModelCard(model, self.capabilities, is_recommended)
            card.selected.connect(self._on_model_selected)
            self.model_cards[model.id] = card
            self.button_group.addButton(card.radio)
            scroll_layout.addWidget(card)

            # Auto-select the installed model or recommended model
            # Block signals to prevent _on_model_selected being called before continue_btn exists
            if model.id == auto_select_id:
                card.radio.blockSignals(True)
                card.radio.setChecked(True)
                card.radio.blockSignals(False)
                self.selected_model_id = model.id

        scroll_layout.addStretch()
        scroll.setWidget(scroll_content)
        layout.addWidget(scroll, 1)

        # Progress section (hidden initially)
        self.progress_frame = QFrame()
        self.progress_frame.setStyleSheet(f"""
            QFrame {{
                background-color: {COLORS["card"]};
                border-radius: 8px;
                padding: 16px;
            }}
        """)
        progress_layout = QVBoxLayout(self.progress_frame)

        self.progress_label = QLabel("Downloading model...")
        self.progress_label.setStyleSheet(f"color: {COLORS['text']}; font-size: 14px;")
        progress_layout.addWidget(self.progress_label)

        self.progress_bar = QProgressBar()
        self.progress_bar.setStyleSheet(f"""
            QProgressBar {{
                background-color: {COLORS["bg"]};
                border-radius: 4px;
                height: 8px;
                text-align: center;
            }}
            QProgressBar::chunk {{
                background-color: {COLORS["accent"]};
                border-radius: 4px;
            }}
        """)
        self.progress_bar.setTextVisible(False)
        progress_layout.addWidget(self.progress_bar)

        self.progress_detail = QLabel("")
        self.progress_detail.setStyleSheet(f"color: {COLORS['text_secondary']}; font-size: 12px;")
        progress_layout.addWidget(self.progress_detail)

        self.progress_frame.hide()
        layout.addWidget(self.progress_frame)

        # Buttons
        button_layout = QHBoxLayout()

        self.skip_btn = QPushButton("Skip for now")
        self.skip_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        self.skip_btn.setStyleSheet(f"""
            QPushButton {{
                background-color: transparent;
                color: {COLORS["text_secondary"]};
                border: 1px solid {COLORS["border"]};
                border-radius: 8px;
                padding: 12px 24px;
                font-size: 14px;
            }}
            QPushButton:hover {{
                background-color: rgba(255, 255, 255, 0.05);
                color: {COLORS["text"]};
            }}
        """)
        self.skip_btn.clicked.connect(self._on_skip)
        button_layout.addWidget(self.skip_btn)

        button_layout.addStretch()

        self.continue_btn = QPushButton("Download & Continue")
        self.continue_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        self.continue_btn.setEnabled(False)
        self.continue_btn.setStyleSheet(f"""
            QPushButton {{
                background-color: {COLORS["accent"]};
                color: white;
                border: none;
                border-radius: 8px;
                padding: 12px 32px;
                font-size: 14px;
                font-weight: bold;
            }}
            QPushButton:hover {{
                background-color: #0070e0;
            }}
            QPushButton:disabled {{
                background-color: {COLORS["card"]};
                color: {COLORS["text_secondary"]};
            }}
        """)
        self.continue_btn.clicked.connect(self._on_continue)
        button_layout.addWidget(self.continue_btn)

        layout.addLayout(button_layout)

        self.stack.addWidget(model_page)

        # --- Page 1: Voice Intelligence opt-out ---
        self.stack.addWidget(self._build_voice_intelligence_page())
        self.stack.addWidget(self._build_email_page())

        # Trigger selection handler for auto-selected model
        if self.selected_model_id:
            self._on_model_selected(self.selected_model_id)

    def _build_voice_intelligence_page(self) -> QWidget:
        """Build the Voice Intelligence TTS opt-out page."""
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(32, 48, 32, 32)
        layout.setSpacing(24)

        # Title
        title = QLabel("Voice Intelligence")
        title.setStyleSheet(f"""
            color: {COLORS["text"]};
            font-size: 24px;
            font-weight: bold;
        """)
        layout.addWidget(title)

        # Description
        desc = QLabel(
            "Your assistant will speak back to you when you use wake word commands."
        )
        desc.setWordWrap(True)
        desc.setStyleSheet(f"color: {COLORS['text_secondary']}; font-size: 15px;")
        layout.addWidget(desc)

        layout.addSpacing(8)

        # Options card
        options_frame = QFrame()
        options_frame.setStyleSheet(f"""
            QFrame {{
                background-color: {COLORS["card"]};
                border-radius: 12px;
                padding: 24px;
            }}
        """)
        options_layout = QVBoxLayout(options_frame)
        options_layout.setSpacing(16)

        # Radio button group
        self.tts_button_group = QButtonGroup(self)

        self.tts_on_radio = QRadioButton("Keep voice feedback on")
        self.tts_on_radio.setChecked(True)
        self.tts_on_radio.setStyleSheet(f"""
            QRadioButton {{
                color: {COLORS["text"]};
                font-size: 15px;
                font-weight: bold;
                spacing: 10px;
            }}
            QRadioButton::indicator {{
                width: 18px;
                height: 18px;
                border-radius: 9px;
                border: 2px solid {COLORS["border"]};
                background-color: transparent;
            }}
            QRadioButton::indicator:checked {{
                border: 2px solid {COLORS["accent"]};
                background-color: {COLORS["accent"]};
            }}
        """)
        self.tts_button_group.addButton(self.tts_on_radio)
        options_layout.addWidget(self.tts_on_radio)

        tts_on_hint = QLabel(
            "Whisper Desk will read responses aloud after wake word commands."
        )
        tts_on_hint.setWordWrap(True)
        tts_on_hint.setStyleSheet(
            f"color: {COLORS['text_secondary']}; font-size: 13px; padding-left: 28px;"
        )
        options_layout.addWidget(tts_on_hint)

        # Divider
        divider = QFrame()
        divider.setFrameShape(QFrame.Shape.HLine)
        divider.setStyleSheet(f"color: {COLORS['border']};")
        options_layout.addWidget(divider)

        self.tts_off_radio = QRadioButton("Turn off voice feedback")
        self.tts_off_radio.setStyleSheet(f"""
            QRadioButton {{
                color: {COLORS["text"]};
                font-size: 15px;
                font-weight: bold;
                spacing: 10px;
            }}
            QRadioButton::indicator {{
                width: 18px;
                height: 18px;
                border-radius: 9px;
                border: 2px solid {COLORS["border"]};
                background-color: transparent;
            }}
            QRadioButton::indicator:checked {{
                border: 2px solid {COLORS["accent"]};
                background-color: {COLORS["accent"]};
            }}
        """)
        self.tts_button_group.addButton(self.tts_off_radio)
        options_layout.addWidget(self.tts_off_radio)

        tts_off_hint = QLabel(
            "Commands still work silently. You can change this later in Settings."
        )
        tts_off_hint.setWordWrap(True)
        tts_off_hint.setStyleSheet(
            f"color: {COLORS['text_secondary']}; font-size: 13px; padding-left: 28px;"
        )
        options_layout.addWidget(tts_off_hint)

        layout.addWidget(options_frame)
        layout.addStretch()

        # Done button
        btn_layout = QHBoxLayout()
        btn_layout.addStretch()

        done_btn = QPushButton("Finish Setup")
        done_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        done_btn.setStyleSheet(f"""
            QPushButton {{
                background-color: {COLORS["accent"]};
                color: white;
                border: none;
                border-radius: 8px;
                padding: 12px 40px;
                font-size: 14px;
                font-weight: bold;
            }}
            QPushButton:hover {{
                background-color: #0070e0;
            }}
        """)
        done_btn.clicked.connect(self._on_tts_finish)
        btn_layout.addWidget(done_btn)

        layout.addLayout(btn_layout)

        return page

    def _build_email_page(self) -> QWidget:
        """Build the optional email tip subscription page (last step)."""
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(40, 40, 40, 40)
        layout.setSpacing(0)

        # Heading
        title = QLabel("Want tips while you explore?")
        title.setStyleSheet("""
            QLabel {
                color: #ffffff;
                font-size: 22px;
                font-weight: 700;
                margin-bottom: 10px;
            }
        """)
        title.setWordWrap(True)
        layout.addWidget(title)

        # Description
        desc = QLabel(
            "We'll send you 8 short emails showing off features most people miss. "
            "One every few days — no spam, unsubscribe any time."
        )
        desc.setStyleSheet("color: #94a3b8; font-size: 13px; line-height: 1.6; margin-bottom: 24px;")
        desc.setWordWrap(True)
        layout.addWidget(desc)

        layout.addSpacing(20)

        # Email input
        self.email_input = QLineEdit()
        self.email_input.setPlaceholderText("your@email.com")
        self.email_input.setStyleSheet("""
            QLineEdit {
                background: rgba(255, 255, 255, 0.05);
                border: 1px solid rgba(255, 255, 255, 0.15);
                border-radius: 8px;
                color: #e2e8f0;
                font-size: 14px;
                padding: 10px 14px;
            }
            QLineEdit:focus {
                border-color: rgba(232, 160, 77, 0.5);
            }
        """)
        layout.addWidget(self.email_input)

        layout.addSpacing(12)

        # Submit button
        submit_btn = QPushButton("Send me tips")
        submit_btn.setStyleSheet("""
            QPushButton {
                background: #e8a04d;
                border: none;
                border-radius: 8px;
                color: #000000;
                font-size: 14px;
                font-weight: 700;
                padding: 10px 20px;
            }
            QPushButton:hover { background: #d4903d; }
        """)
        submit_btn.setCursor(Qt.CursorShape.PointingHandCursor)

        def _on_submit():
            email = self.email_input.text().strip()
            # Fire-and-forget in a daemon thread — MUST NOT block the Qt main thread
            if email:
                def _post():
                    try:
                        data = _json.dumps({"email": email, "source": "app"}).encode()
                        req = urllib.request.Request(
                            "https://whisperdesk.net/api/email/subscribe",
                            data=data,
                            headers={"Content-Type": "application/json"},
                            method="POST",
                        )
                        urllib.request.urlopen(req, timeout=3)
                    except Exception:
                        pass  # Silent failure — never blocks UI
                threading.Thread(target=_post, daemon=True).start()
            self.accept()  # Close dialog immediately, regardless of network (positive close)

        submit_btn.clicked.connect(_on_submit)
        layout.addWidget(submit_btn)

        layout.addSpacing(8)

        # Skip link
        skip_link = QPushButton("Skip")
        skip_link.setStyleSheet("""
            QPushButton {
                background: none;
                border: none;
                color: #64748b;
                font-size: 13px;
                padding: 4px;
            }
            QPushButton:hover { color: #94a3b8; }
        """)
        skip_link.setCursor(Qt.CursorShape.PointingHandCursor)
        # Use accept() (not _on_skip) — user completed setup, this is a positive close
        skip_link.clicked.connect(self.accept)
        layout.addWidget(skip_link)

        layout.addStretch()
        return page

    def _on_tts_finish(self):
        """Save TTS preference and advance to the optional email tips page."""
        if self.tts_off_radio.isChecked():
            try:
                from config import get_state
                state = get_state()
                state.set("voice_intelligence.tts_enabled", False)
            except Exception as e:
                print(f"Failed to save TTS preference: {e}")
        # Advance to email tips page (page index 2) instead of closing
        self.stack.setCurrentIndex(2)

    def _get_logo_path(self) -> Optional[Path]:
        """Get logo path."""
        from config.paths import get_bundle_dir
        base = get_bundle_dir()

        for name in ["whisper-desk-logo_transparent_bg.png", "whisper-desk-logo.png"]:
            path = base / "resources" / name
            if path.exists():
                return path
        return None

    def _add_system_info(self, layout: QVBoxLayout):
        """Add system info card."""
        info_frame = QFrame()
        info_frame.setStyleSheet(f"""
            QFrame {{
                background-color: {COLORS["card"]};
                border-radius: 8px;
                padding: 16px;
            }}
        """)
        info_layout = QHBoxLayout(info_frame)

        # System specs
        specs_layout = QVBoxLayout()

        # GPU info
        if self.capabilities.has_nvidia_gpu:
            gpu_text = f"{self.capabilities.gpu_name}"
            if self.capabilities.vram_gb:
                gpu_text += f" ({self.capabilities.vram_gb:.0f}GB VRAM)"
            gpu_color = COLORS["success"]
        else:
            gpu_text = "No NVIDIA GPU detected (CPU mode)"
            gpu_color = COLORS["warning"]

        gpu_label = QLabel(f"GPU: {gpu_text}")
        gpu_label.setStyleSheet(f"color: {gpu_color}; font-size: 14px;")
        specs_layout.addWidget(gpu_label)

        # RAM info
        ram_label = QLabel(f"RAM: {self.capabilities.total_ram_gb:.0f}GB")
        ram_label.setStyleSheet(f"color: {COLORS['text_secondary']}; font-size: 13px;")
        specs_layout.addWidget(ram_label)

        info_layout.addLayout(specs_layout)
        info_layout.addStretch()

        # Tier badge
        tier_text = {
            SystemTier.SUPPORTED_GPU: ("High Performance", COLORS["success"]),
            SystemTier.WEAK_GPU: ("Basic GPU", COLORS["warning"]),
            SystemTier.CPU_ONLY: ("CPU Only", COLORS["text_secondary"]),
        }
        text, color = tier_text.get(self.capabilities.tier, ("Unknown", COLORS["text_secondary"]))

        tier_label = QLabel(text)
        tier_label.setStyleSheet(f"""
            background-color: {color};
            color: white;
            font-size: 12px;
            font-weight: bold;
            padding: 6px 12px;
            border-radius: 4px;
        """)
        info_layout.addWidget(tier_label)

        layout.addWidget(info_frame)

    def _on_model_selected(self, model_id: str):
        """Handle model selection."""
        self.selected_model_id = model_id
        self.continue_btn.setEnabled(True)

        # Update button text based on whether model is installed
        status = self.model_manager.get_model_status(model_id)
        if status == ModelStatus.INSTALLED:
            self.continue_btn.setText("Continue")
        else:
            # Get download size
            model = next((m for m, s in self.model_manager.get_inventory() if m.id == model_id), None)
            if model:
                size_mb = model.size_bytes / (1024 * 1024)
                if size_mb > 1024:
                    size_str = f"{size_mb / 1024:.1f}GB"
                else:
                    size_str = f"{size_mb:.0f}MB"
                self.continue_btn.setText(f"Download ({size_str}) & Continue")
            else:
                self.continue_btn.setText("Download & Continue")

    def _on_continue(self):
        """Handle continue button."""
        if not self.selected_model_id:
            return

        # Check if model needs downloading
        status = self.model_manager.get_model_status(self.selected_model_id)
        if status == ModelStatus.INSTALLED:
            self._finish_setup()
        else:
            self._start_download()

    def _start_download(self):
        """Start downloading the selected model."""
        if self.download_worker and self.download_worker.isRunning():
            return

        # Show progress
        self.progress_frame.show()
        self.progress_bar.setValue(0)
        self.progress_label.setText(f"Downloading {self.selected_model_id}...")
        self.progress_detail.setText("Starting download...")

        # Disable buttons
        self.continue_btn.setEnabled(False)
        self.continue_btn.setText("Downloading...")
        self.skip_btn.setText("Cancel")

        # Disable model selection
        for card in self.model_cards.values():
            card.setEnabled(False)

        # Start download
        self.download_worker = DownloadWorker(self.model_manager, self.selected_model_id)
        self.download_worker.progress.connect(self._on_download_progress)
        self.download_worker.completed.connect(self._on_download_complete)
        self.download_worker.start()

    def _on_download_progress(self, downloaded: int, total: int):
        """Handle download progress."""
        if total > 0:
            percent = int((downloaded / total) * 100)
            self.progress_bar.setValue(percent)

            # Format sizes
            dl_mb = downloaded / (1024 * 1024)
            total_mb = total / (1024 * 1024)
            if total_mb > 1024:
                self.progress_detail.setText(
                    f"{dl_mb / 1024:.1f}GB / {total_mb / 1024:.1f}GB ({percent}%)"
                )
            else:
                self.progress_detail.setText(
                    f"{dl_mb:.0f}MB / {total_mb:.0f}MB ({percent}%)"
                )

    def _on_download_complete(self, success: bool, message: str):
        """Handle download completion."""
        self.download_worker = None

        if success:
            self.progress_label.setText("Download complete!")
            self.progress_detail.setText("Verifying integrity...")

            # Verify model
            QTimer.singleShot(500, self._verify_and_finish)
        else:
            self.progress_label.setText("Download failed")

            # Check if this looks like a URL/connection failure
            is_url_failure = any(x in message.lower() for x in [
                'url error', 'http error', 'connection', 'timeout',
                'all download urls failed', 'ssl', 'certificate'
            ])

            if is_url_failure:
                # Show manual download instructions
                self._show_manual_download_help(message)
            else:
                self.progress_detail.setText(message)

            # Re-enable UI
            self.continue_btn.setEnabled(True)
            self.continue_btn.setText("Retry Download")
            self.skip_btn.setText("Skip for now")
            for card in self.model_cards.values():
                card.setEnabled(True)

    def _show_manual_download_help(self, error_message: str):
        """Show manual download instructions when automatic download fails."""
        # Get the selected model info
        model = next(
            (m for m, status in self.model_manager.get_inventory() if m.id == self.selected_model_id),
            None
        )

        if model:
            # Build help text with model info
            help_text = (
                f"Automatic download failed. You can download the model manually:\n\n"
                f"1. Download: {model.filename}\n"
                f"2. Place it in: {self.model_manager.models_dir}\n"
            )

            if model.download_url:
                help_text += f"\nPrimary URL: {model.download_url[:60]}..."

            # Add Hugging Face search suggestion
            help_text += (
                f"\n\nAlternatively, search for '{model.filename}' on huggingface.co"
            )

            self.progress_detail.setText(help_text)
            self.progress_detail.setWordWrap(True)
        else:
            self.progress_detail.setText(error_message)

    def _verify_and_finish(self):
        """Verify downloaded model and finish setup."""
        # Verify integrity
        is_valid = self.model_manager.verify_model(self.selected_model_id)

        if is_valid:
            self.progress_detail.setText("Model verified successfully!")
            QTimer.singleShot(500, self._finish_setup)
        else:
            self.progress_label.setText("Verification failed")
            self.progress_detail.setText("Model file may be corrupted. Try downloading again.")

            self.continue_btn.setEnabled(True)
            self.continue_btn.setText("Retry Download")
            self.skip_btn.setText("Skip for now")
            for card in self.model_cards.values():
                card.setEnabled(True)

    def _finish_setup(self):
        """Finish model setup and advance to the Voice Intelligence page."""
        if self.selected_model_id:
            # Set as active model
            self.model_manager.set_active_model(self.selected_model_id)
            self.setup_complete.emit(self.selected_model_id)

        # Advance to the Voice Intelligence opt-out page
        self.stack.setCurrentIndex(1)

    def _on_skip(self):
        """Handle skip/cancel button."""
        if self.download_worker and self.download_worker.isRunning():
            # Cancel download
            self.download_worker.cancel()
            self.download_worker.wait(2000)
            self.progress_frame.hide()
            self.continue_btn.setEnabled(True)
            self._on_model_selected(self.selected_model_id)
            self.skip_btn.setText("Skip for now")
            for card in self.model_cards.values():
                card.setEnabled(True)
        else:
            # Skip setup
            self.reject()


def needs_first_run_setup() -> bool:
    """Check if first-run setup is needed.

    Returns True if:
    - No model is currently active (even if models are installed),
      so the user can pick/upgrade on first install
    - The active model file doesn't exist
    """
    try:
        manager = get_model_manager()

        # Check if any model is active
        active = manager.get_active_model()
        if not active:
            return True

        return False
    except Exception as e:
        print(f"Error checking first-run status: {e}")
        return False


def show_first_run_setup(parent=None) -> Optional[str]:
    """Show the first-run setup dialog.

    Returns the selected model ID, or None if skipped.
    """
    dialog = FirstRunSetupDialog(parent)
    result = dialog.exec()

    if result == QDialog.DialogCode.Accepted:
        return dialog.selected_model_id
    return None
