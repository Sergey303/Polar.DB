from pathlib import Path
import shutil
root=Path('/workspace/Polar.DB/benchmarks/results/index-evolution/20261117T112503Z-094270d1')
source=root/'_build/old'
target=root/'_build/old-cached'
if target.exists(): raise SystemExit('REFUSE overwrite')
shutil.copytree(source,target,ignore=shutil.ignore_patterns('bin','obj'))
p=target/'src/Polar.DB/IndexKey32Comp.cs'
s=p.read_text(encoding='utf-8-sig')
before='        UniversalSequenceBase keyoffsets;'
after='        UniversalSequenceBase keyoffsets;\n        private object[][]? _microCachedPairs; // Experimental only: keep decoded sorted pairs in process memory.'
assert s.count(before)==1
s=s.replace(before,after)
needle='            // Записываем\n            keyoffsets.Clear();'
replacement='            // MICRO-EXPERIMENT: freeze decoded index pairs. Identical pairs, keys, offsets and Scale.\n            _microCachedPairs = new object[ne][];\n            for (int i = 0; i < ne; i++) _microCachedPairs[i] = new object[] { keys[i], offsets[i] };\n            // Записываем\n            keyoffsets.Clear();'
assert s.count(needle)==1
s=s.replace(needle,replacement)
needle2='return keyoffsets.ElementValues(keyoffsets.ElementOffset(start), number)\n                    .Where(pair => (int)((object[])pair)[0] == key)'
replacement2='return ReadCachedPairs(start, number)\n                    .Where(pair => (int)((object[])pair)[0] == key)'
assert s.count(needle2)==1
s=s.replace(needle2,replacement2)
marker='        private IEnumerable<long> BinarySearchByKey(long start, long number, int key)'
helper='        private IEnumerable<object> ReadCachedPairs(long start, long number)\n        {\n            for (long i = start; i < start + number; i++) yield return _microCachedPairs![(int)i];\n        }\n\n'
assert s.count(marker)==1
s=s.replace(marker,helper+marker)
p.write_text(s)
print(target, 'patch ok', 'old SHA', __import__('hashlib').sha256((source/'src/Polar.DB/IndexKey32Comp.cs').read_bytes()).hexdigest())
