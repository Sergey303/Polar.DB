from pathlib import Path
import shutil
root=Path('/workspace/Polar.DB/benchmarks/results/index-evolution/20261117T112503Z-094270d1');source=root/'_build/old-cached';target=root/'_build/old-cached-alloc'
if target.exists(): raise SystemExit('Refusing overwrite')
shutil.copytree(source,target,ignore=shutil.ignore_patterns('bin','obj'))
p=target/'src/Polar.DB/IndexKey32Comp.cs';s=p.read_text()
old='yield return _microCachedPairs![(int)i];'
new='yield return new object[] { (int)_microCachedPairs![(int)i][0], (long)_microCachedPairs[(int)i][1] };'
assert s.count(old)==1;s=s.replace(old,new);p.write_text(s);print('patched',p)
