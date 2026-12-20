import sys, os
sys.path.insert(0, os.path.dirname(__file__))
import api_tests as t
role = sys.argv[1] if len(sys.argv) > 1 else "User"
print(t.make_token(t.load_secret(None), role, sub="SCM_" + role))
