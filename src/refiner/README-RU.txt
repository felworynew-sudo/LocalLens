Дополнительный локальный перевод с английского на русский

Этот модуль используется только после выдачи первого перевода и при достаточном объёме доступной памяти. Он запускается как подчинённый процесс LocalLens, работает на CPU в один поток и обменивается строками через локальные потоки ввода и вывода. Самостоятельная установка Python не нужна.

Чтобы отключить модуль, закройте LocalLens и запустите программу с переменной окружения LOCALLENS_OPUS=0. В этом режиме при достаточном запасе памяти возможна повторная обработка штатным движком. Значение LOCALLENS_REFINE=0 отключает весь фоновый проход.

Модель Helsinki-NLP/opus-mt-en-ru
https://huggingface.co/Helsinki-NLP/opus-mt-en-ru
Сборка int8 для CTranslate2
https://huggingface.co/ordois/opus-mt-en-ru-ctranslate2-int8
SHA-256 архива f4c3ab9becb25549673ae407c5db73f86bcf57719426e497c592415a5b512bcd
Список контрольных сумм модели приведён в opus-mt-en-ru-ctranslate2-int8/manifest.json.

В комплекте сокращённая среда CPython 3.12.10 для Windows x64, CTranslate2 4.9.5 и SentencePiece 0.2.3. Сведения о компонентах
https://www.python.org/downloads/release/python-31210/
https://github.com/OpenNMT/CTranslate2
https://github.com/google/sentencepiece
Лицензия среды Python приведена в runtime/LICENSE.txt.
