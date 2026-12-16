import pathlib, runpy, unittest
pool=runpy.run_path(str(pathlib.Path(__file__).with_name('cascade-pool.py')))
rank,sample=pool['rank'],pool['sample']

class PoolTest(unittest.TestCase):
    def test_backup_and_recovery(self):
        backup=dict(port=31343,active=0,total=0,reserve=True,ready=True)
        routes=[self.a,backup]
        self.a['active']=20
        self.assertIs(rank(routes,10)[0],self.a)
        for _ in range(3):pool['health'](self.a,False)
        self.assertIs(rank(routes,10)[0],backup)
        pool['health'](self.a,True)
        self.assertIs(rank(routes,10)[0],backup)
        pool['health'](self.a,True)
        self.assertIs(rank(routes,10)[0],self.a)
        self.a['ready']=False
        self.assertEqual(rank(routes,10),[backup])

    def test_no_external_dependency_when_probe_target_unavailable(self):
        for c in (self.a,self.b):
            for _ in range(3):pool['health'](c,False)
        self.assertEqual(len(rank([self.a,self.b],10)),2)

    def setUp(self):
        self.a=dict(ready=True,active=0,total=0,port=1)
        self.b=dict(ready=True,active=1,total=1,port=2)
    def test_bulk(self):
        self.b['active']=10
        sample(self.a,'rtt:50/2 bytes_received:0',10)
        sample(self.a,'rtt:50/2 bytes_received:2000000',12)
        self.assertIs(rank([self.a,self.b],12)[0],self.b)
        self.assertIs(rank([self.a,self.b],21)[0],self.a)
    def test_recovery(self):
        for i in range(4):sample(self.a,'rtt:250/2',10+i*2)
        self.assertTrue(self.a['blocked'])
        self.assertEqual(rank([self.a],16),[self.a])
        for i in range(3):sample(self.a,'rtt:50/2',18+i*2)
        self.assertFalse(self.a['blocked'])
    def test_unavailable(self):
        self.a['ready']=False
        self.assertEqual(rank([self.a,self.b],1),[self.b])
    def test_retrans(self):
        for i in range(4):sample(self.a,f'rtt:50 bytes_sent:{100000*i} bytes_retrans:{20000*i}',10+i*2)
        self.assertTrue(self.a['blocked'])
if __name__=='__main__':unittest.main()
