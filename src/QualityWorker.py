"""LocalLens optional offline OPUS-MT worker. UTF-8 JSON arrays, stdin/stdout only."""
import os
import sys
import json
from pathlib import Path
for key in ("OMP_NUM_THREADS","OPENBLAS_NUM_THREADS","MKL_NUM_THREADS","NUMEXPR_NUM_THREADS"):
    os.environ[key]="1"
import ctranslate2
import sentencepiece as spm

base = Path(__file__).resolve().parent / "opus-mt-en-ru-ctranslate2-int8"
# Python handles Unicode Windows paths. Keep narrow filenames passed to
# native libraries relative to this dedicated worker model directory.
os.chdir(base)
enc = spm.SentencePieceProcessor(model_file="source.spm")
dec = spm.SentencePieceProcessor(model_file="target.spm")
translator = ctranslate2.Translator(".",device="cpu",compute_type="int8",
                                    inter_threads=1,intra_threads=1)
def render(lines):
    pieces = [enc.encode(s, out_type=str) + ["</s>"] for s in lines]
    results = translator.translate_batch(pieces,beam_size=4,max_input_length=384,
                                        max_decoding_length=280,disable_unk=True,
                                        repetition_penalty=1.07,no_repeat_ngram_size=4)
    return [dec.decode(item.hypotheses[0]).strip() for item in results]

for line in sys.stdin.buffer:
    batch = json.loads(line.decode("utf-8-sig"))
    if not isinstance(batch,list) or len(batch)>8 or any(not isinstance(s,str) or len(s)>400 for s in batch):
        raise ValueError("Invalid input shape")
    sys.stdout.buffer.write((json.dumps(render(batch),ensure_ascii=False)+"\n").encode("utf-8"))
    sys.stdout.buffer.flush()
