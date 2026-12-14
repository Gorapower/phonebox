'use strict';
// PhoneBox interface translations for T3 Code threads on the AI sessions widget. See docs/DEVELOPMENT.md for the locale checks.
// Loads after locale-zz-night.js and uses its deep merge (check-release.py parses the literal below).
window.PhoneBoxLocaleData = Object.assign(pbNightMerge(window.PhoneBoxLocaleData || {}, {
  "en": {"strings": {"s.t3.sessions": "Watch T3 Code threads", "s.t3.shareSessionTitles": "Show T3 Code thread titles", "s.t3.projectFolders": "Only these project folders, one per line (empty shows every project)"}},
  "tr": {"strings": {"s.t3.sessions": "T3 Code konuşmalarını izle", "s.t3.shareSessionTitles": "T3 Code konuşma başlıklarını göster", "s.t3.projectFolders": "Yalnızca bu proje klasörleri, her satıra bir tane (boş bırakılırsa tüm projeler)"}},
  "de": {"strings": {"s.t3.sessions": "T3 Code-Threads beobachten", "s.t3.shareSessionTitles": "Titel der T3 Code-Threads anzeigen", "s.t3.projectFolders": "Nur diese Projektordner, einer pro Zeile (leer zeigt alle Projekte)"}},
  "fr": {"strings": {"s.t3.sessions": "Surveiller les fils T3 Code", "s.t3.shareSessionTitles": "Afficher les titres des fils T3 Code", "s.t3.projectFolders": "Uniquement ces dossiers de projet, un par ligne (vide : tous les projets)"}},
  "es": {"strings": {"s.t3.sessions": "Supervisar hilos de T3 Code", "s.t3.shareSessionTitles": "Mostrar títulos de hilos de T3 Code", "s.t3.projectFolders": "Solo estas carpetas de proyecto, una por línea (vacío muestra todos los proyectos)"}},
  "it": {"strings": {"s.t3.sessions": "Monitora i thread di T3 Code", "s.t3.shareSessionTitles": "Mostra i titoli dei thread di T3 Code", "s.t3.projectFolders": "Solo queste cartelle di progetto, una per riga (vuoto mostra tutti i progetti)"}},
  "pt": {"strings": {"s.t3.sessions": "Monitorizar conversas do T3 Code", "s.t3.shareSessionTitles": "Mostrar títulos das conversas do T3 Code", "s.t3.projectFolders": "Apenas estas pastas de projeto, uma por linha (vazio mostra todos os projetos)"}},
  "pt-BR": {"strings": {"s.t3.sessions": "Monitorar conversas do T3 Code", "s.t3.shareSessionTitles": "Mostrar títulos das conversas do T3 Code", "s.t3.projectFolders": "Somente estas pastas de projeto, uma por linha (vazio mostra todos os projetos)"}},
  "ro": {"strings": {"s.t3.sessions": "Monitorizează firele T3 Code", "s.t3.shareSessionTitles": "Afișează titlurile firelor T3 Code", "s.t3.projectFolders": "Doar aceste foldere de proiect, unul pe linie (gol afișează toate proiectele)"}},
  "nl": {"strings": {"s.t3.sessions": "T3 Code-threads volgen", "s.t3.shareSessionTitles": "Titels van T3 Code-threads tonen", "s.t3.projectFolders": "Alleen deze projectmappen, één per regel (leeg toont alle projecten)"}},
  "pl": {"strings": {"s.t3.sessions": "Monitoruj wątki T3 Code", "s.t3.shareSessionTitles": "Pokaż tytuły wątków T3 Code", "s.t3.projectFolders": "Tylko te foldery projektów, po jednym w wierszu (puste pokazuje wszystkie projekty)"}},
  "ru": {"strings": {"s.t3.sessions": "Отслеживать обсуждения T3 Code", "s.t3.shareSessionTitles": "Показывать заголовки обсуждений T3 Code", "s.t3.projectFolders": "Только эти папки проектов, по одной на строку (пусто — все проекты)"}},
  "el": {"strings": {"s.t3.sessions": "Παρακολούθηση νημάτων T3 Code", "s.t3.shareSessionTitles": "Εμφάνιση τίτλων νημάτων T3 Code", "s.t3.projectFolders": "Μόνο αυτοί οι φάκελοι έργων, ένας ανά γραμμή (κενό: όλα τα έργα)"}},
  "vi": {"strings": {"s.t3.sessions": "Theo dõi luồng T3 Code", "s.t3.shareSessionTitles": "Hiện tiêu đề luồng T3 Code", "s.t3.projectFolders": "Chỉ các thư mục dự án này, mỗi dòng một thư mục (để trống để hiện mọi dự án)"}},
  "zh": {"strings": {"s.t3.sessions": "监控 T3 Code 会话", "s.t3.shareSessionTitles": "显示 T3 Code 会话标题", "s.t3.projectFolders": "仅这些项目文件夹，每行一个（留空则显示所有项目）"}},
  "ja": {"strings": {"s.t3.sessions": "T3 Code のスレッドを監視", "s.t3.shareSessionTitles": "T3 Code のスレッドタイトルを表示", "s.t3.projectFolders": "これらのプロジェクトフォルダーのみ（1行に1つ、空欄ならすべてのプロジェクト）"}},
  "ko": {"strings": {"s.t3.sessions": "T3 Code 스레드 모니터링", "s.t3.shareSessionTitles": "T3 Code 스레드 제목 표시", "s.t3.projectFolders": "이 프로젝트 폴더만, 한 줄에 하나씩 (비워 두면 모든 프로젝트)"}},
  "id": {"strings": {"s.t3.sessions": "Pantau utas T3 Code", "s.t3.shareSessionTitles": "Tampilkan judul utas T3 Code", "s.t3.projectFolders": "Hanya folder proyek ini, satu per baris (kosong menampilkan semua proyek)"}},
  "th": {"strings": {"s.t3.sessions": "ติดตามเธรด T3 Code", "s.t3.shareSessionTitles": "แสดงชื่อเธรด T3 Code", "s.t3.projectFolders": "เฉพาะโฟลเดอร์โปรเจกต์เหล่านี้ หนึ่งโฟลเดอร์ต่อบรรทัด (เว้นว่างเพื่อแสดงทุกโปรเจกต์)"}},
  "uk": {"strings": {"s.t3.sessions": "Стежити за обговореннями T3 Code", "s.t3.shareSessionTitles": "Показувати заголовки обговорень T3 Code", "s.t3.projectFolders": "Лише ці папки проєктів, по одній на рядок (порожньо — усі проєкти)"}},
  "hi": {"strings": {"s.t3.sessions": "T3 Code थ्रेड पर नज़र रखें", "s.t3.shareSessionTitles": "T3 Code थ्रेड के शीर्षक दिखाएँ", "s.t3.projectFolders": "केवल ये प्रोजेक्ट फ़ोल्डर, हर पंक्ति में एक (खाली छोड़ने पर सभी प्रोजेक्ट)"}},
  "cs": {"strings": {"s.t3.sessions": "Sledovat vlákna T3 Code", "s.t3.shareSessionTitles": "Zobrazit názvy vláken T3 Code", "s.t3.projectFolders": "Pouze tyto složky projektů, jedna na řádek (prázdné zobrazí všechny projekty)"}},
  "ar": {"strings": {"s.t3.sessions": "مراقبة محادثات T3 Code", "s.t3.shareSessionTitles": "عرض عناوين محادثات T3 Code", "s.t3.projectFolders": "هذه المجلدات فقط، مجلد واحد في كل سطر (اتركه فارغًا لعرض كل المشاريع)"}},
  "fa": {"strings": {"s.t3.sessions": "پیگیری رشته‌های T3 Code", "s.t3.shareSessionTitles": "نمایش عنوان رشته‌های T3 Code", "s.t3.projectFolders": "فقط این پوشه‌های پروژه، هر خط یکی (خالی یعنی همه پروژه‌ها)"}},
  "zh-Hant": {"strings": {"s.t3.sessions": "監控 T3 Code 對話", "s.t3.shareSessionTitles": "顯示 T3 Code 對話標題", "s.t3.projectFolders": "僅這些專案資料夾，每行一個（留空則顯示所有專案）"}}
}));
