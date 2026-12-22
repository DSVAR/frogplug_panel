"""Read the paired measurements without printing addresses or keys."""
import datetime, json, statistics, math, sys, pathlib
source=pathlib.Path('/var/lib/frogplug-observe/measurements.jsonl')
rows=[json.loads(line) for line in source.read_text().splitlines() if line.endswith('}')]
if not rows:
    sys.exit('No completed samples')
print('UTC start',datetime.datetime.fromtimestamp(rows[0]['now'],datetime.timezone.utc),'span_h', round((rows[-1]['now']-rows[0]['now'])/3600,2),'n',len(rows))
print('missing or stale snapshots',sum(not 0<=r['now']-r['last']<40 for r in rows))
for port in (32343,32543,32443,32643):
    data=[d for r in rows for d in r['results'] if d['port']==port]
    times=sorted(d['ms'] for d in data if d['ms'] is not None)
    if not times:
        print(port,'no responses')
        continue
    usage=[d['resource'] for d in data if d['resource']]
    print(port,'ok',len(times),'fail',len(rows)-len(times),'p50/95/99/max',[times[math.ceil(q*len(times))-1] for q in (.5,.95,.99,1)],'over500',sum(v>500 for v in times))
    if usage:
        pairs=list(zip(usage,usage[1:]))
        resets=sum(b['cpu']<a['cpu'] for a,b in pairs)
        cpu=sum(b['cpu']-(a['cpu'] if b['cpu']>=a['cpu'] else 0) for a,b in pairs)
        print('  resets',resets,'cpu_s_lower_bound',round(cpu/1e6,1),'memory_MiB start/max/end',[round(r['memory']/1048576,1) for r in (usage[0],max(usage,key=lambda d:d['memory']),usage[-1])],'fd start/max/end',[r['fd'] for r in (usage[0],max(usage,key=lambda d:d['fd']),usage[-1])])
for first in (32343,32443):
    pairs=[]
    for row in rows:
        values={x['port']:x['ms'] for x in row['results'] if x['ms'] is not None}
        if first in values and first+200 in values:pairs.append(values[first+200]-values[first])
    if pairs:
        print('paired C#-Python',first,'median_ms',round(statistics.median(pairs),2),'C# slower by >100ms',sum(v>100 for v in pairs))
