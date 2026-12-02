"""复用测试平台打包器生成首个旧模型、后续非线性模型的DVS。"""

import argparse
import importlib.util
import json
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--packer", type=Path, required=True)
    parser.add_argument("--legacy-model", type=Path, required=True)
    parser.add_argument("--nonlinear-model", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.absolute()
    if output.exists() or not output.parent.is_dir() or output.suffix.lower() != ".dvst":
        raise ValueError("请在已有工作目录中指定新的.dvst文件")
    spec = importlib.util.spec_from_file_location("existing_dvs_packer", args.packer.resolve(strict=True))
    packer = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(packer)
    graph = json.loads(Path(__file__).with_name("mixed_model_input.json").read_text(encoding="utf-8"))
    objects = [("pipeline.json", json.dumps(graph, ensure_ascii=False).encode("utf-8")),
               ("legacy.dvt", args.legacy_model.read_bytes()),
               ("nonlinear.dvt", args.nonlinear_model.read_bytes())]
    packer.pack_dvs_objects(output, objects)
    loaded = packer.read_dvs_objects(output)
    if loaded != dict(objects):
        raise ValueError("打包后读回的流程或模型字节不一致")
    print(json.dumps({"output": str(output), "size": output.stat().st_size,
                      "files": {name: len(data) for name, data in loaded.items()},
                      "nodes": [{"id": node["id"], "order": node["order"], "type": node["type"]}
                                for node in json.loads(loaded["pipeline.json"])["nodes"]]}, ensure_ascii=False))


if __name__ == "__main__":
    main()
