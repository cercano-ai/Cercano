import sys
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parent))
import real_bundle
def profile(root,path):
    return real_bundle.profile(root)
if __name__ == "__main__":
    from controls import main
    main()
