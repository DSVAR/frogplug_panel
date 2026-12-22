"""Emit deterministic NDJSON vectors for FrogPlug.Agent --cascade-replay."""
import contextlib
import io
import json
import pathlib
import random
import runpy
import sys

source = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else pathlib.Path(__file__).with_name('cascade-pool.py')
policy = runpy.run_path(str(source))
rng = random.Random(20261217)
now = 0
for size in (8, 4):
    routes = {}
    for step in range(1500):
        now += rng.choice([1, 2, 2, 2, 2, 3, 8])
        inputs = []
        for i in range(size + 1):
            port = 20000 + size * 100 + i
            reserve = i == size
            if port not in routes or rng.random() < .02:
                routes[port] = dict(port=port, reserve=reserve, generation=now,
                                    sent=0, rx=0, retrans=0, total=0, cost=0)
            c = routes[port]
            c.update(ready=rng.random() > .1, active=rng.randrange(9), total=c['total'] + rng.randrange(3))
            success = rng.choice([True, True, False, None])
            sample = None
            with contextlib.redirect_stdout(io.StringIO()):
                if success is not None:
                    policy['health'](c, success)
                if not reserve and c['ready']:
                    c['sent'] += rng.randrange(200000)
                    c['rx'] += rng.choice([0, 1000, 300000, 2000000])
                    c['retrans'] += rng.randrange(18000)
                    sample = dict(Rtt=rng.choice([0, 50, 124, 125, 180, 181, 250]), Sent=c['sent'],
                                  Received=c['rx'], Retrans=c['retrans'], Backoff=rng.randrange(3))
                    policy['sample'](c, 'rtt:{Rtt} bytes_sent:{Sent} bytes_received:{Received} bytes_retrans:{Retrans} backoff:{Backoff}'.format(**sample), now)
            inputs.append(dict(Port=port, Reserve=reserve, Generation=c['generation'], Ready=c['ready'],
                               Active=c['active'], Total=c['total'], Success=success, Sample=sample))
        order = [c['port'] for c in policy['rank'](routes.values(), now)]
        print(json.dumps(dict(Time=now, Channels=inputs, Expected=order), separators=(',', ':')))
