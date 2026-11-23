namespace BirdCam.Infrastructure.Species;

/// <summary>
/// Python-скрипт обучения EfficientNet-B2 на кропах. Пишется в species/train.py,
/// общается с приложением строками BIRDCAM:{json}.
/// </summary>
public static class SpeciesTrainingScript
{
    public const string FileName = "train.py";

    public const string Content = """
import argparse
import json
import os
import platform
import sys
import time
import traceback
from pathlib import Path

os.environ.setdefault("MPLBACKEND", "Agg")
os.environ.setdefault("TQDM_DISABLE", "1")
os.environ.setdefault("HF_HUB_DISABLE_PROGRESS_BARS", "1")


def emit(kind, **payload):
    data = {"kind": kind}
    data.update(payload)
    print("BIRDCAM:" + json.dumps(data, ensure_ascii=False), flush=True)


def as_float(value):
    try:
        if value is None:
            return None
        if hasattr(value, "item"):
            value = value.item()
        number = float(value)
        if number != number or number in (float("inf"), float("-inf")):
            return None
        return number
    except Exception:
        return None


def main():
    parser = argparse.ArgumentParser(description="BirdCam species classifier")
    parser.add_argument("--data", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--epochs", type=int, default=40)
    parser.add_argument("--batch", type=int, default=16)
    parser.add_argument("--imgsz", type=int, default=260)
    parser.add_argument("--device", default="cpu")
    parser.add_argument("--workers", type=int, default=2)
    parser.add_argument("--lr", type=float, default=0.0003)
    parser.add_argument("--model", default="efficientnet_b2")
    parser.add_argument("--patience", type=int, default=8)
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument("--no-export", action="store_true")
    args = parser.parse_args()

    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    data_root = Path(args.data).resolve()
    train_dir = data_root / "train"
    val_dir = data_root / "val"
    output = Path(args.output).resolve()
    output.mkdir(parents=True, exist_ok=True)

    if not train_dir.exists() or not val_dir.exists():
        emit("error", message=f"train/val not found in {data_root}")
        return 2

    try:
        import numpy as np
        import torch
        import torch.nn as nn
        from torch.utils.data import DataLoader
        from torchvision import datasets, transforms
        import timm
        from sklearn.metrics import classification_report, confusion_matrix, f1_score
    except Exception as exc:
        emit("error", message="import failed: " + str(exc), traceback=traceback.format_exc())
        return 3

    device_arg = str(args.device).strip()
    use_cuda = device_arg.lower() != "cpu"
    if use_cuda and not torch.cuda.is_available():
        emit("error", message="CUDA/ROCm device is unavailable")
        return 4

    device = torch.device("cuda" if use_cuda else "cpu")
    if use_cuda:
        try:
            torch.cuda.set_device(int(device_arg))
        except Exception:
            torch.cuda.set_device(0)

    torch.manual_seed(args.seed)
    np.random.seed(args.seed)
    if use_cuda:
        torch.cuda.manual_seed_all(args.seed)

    is_hip = bool(getattr(getattr(torch, "version", None), "hip", None))
    use_amp = use_cuda and not (platform.system() == "Windows" and is_hip)

    normalize = transforms.Normalize(
        mean=[0.485, 0.456, 0.406],
        std=[0.229, 0.224, 0.225],
    )

    train_transform = transforms.Compose([
        transforms.RandomResizedCrop(args.imgsz, scale=(0.6, 1.0)),
        transforms.RandomHorizontalFlip(),
        transforms.RandomRotation(8),
        transforms.ColorJitter(brightness=0.2, contrast=0.2, saturation=0.2, hue=0.02),
        transforms.ToTensor(),
        normalize,
    ])
    val_transform = transforms.Compose([
        transforms.Resize((args.imgsz, args.imgsz)),
        transforms.ToTensor(),
        normalize,
    ])

    train_dataset = datasets.ImageFolder(train_dir, transform=train_transform)
    val_dataset = datasets.ImageFolder(val_dir, transform=val_transform)
    if train_dataset.classes != val_dataset.classes:
        emit("error", message="train/val classes differ")
        return 5

    classes = list(train_dataset.classes)
    if len(classes) < 2:
        emit("error", message="need at least 2 classes")
        return 6

    counts = np.bincount([target for _, target in train_dataset.samples], minlength=len(classes))
    weights = [0.0 if count == 0 else float(len(train_dataset) / (len(classes) * count)) for count in counts]
    weight_tensor = torch.tensor(weights, dtype=torch.float32, device=device)

    train_loader = DataLoader(
        train_dataset,
        batch_size=args.batch,
        shuffle=True,
        num_workers=args.workers,
        pin_memory=use_cuda,
        drop_last=False,
    )
    val_loader = DataLoader(
        val_dataset,
        batch_size=args.batch,
        shuffle=False,
        num_workers=args.workers,
        pin_memory=use_cuda,
        drop_last=False,
    )

    emit(
        "start",
        classes=classes,
        train=len(train_dataset),
        val=len(val_dataset),
        model=args.model,
        device=str(device),
        amp=use_amp,
    )

    model = timm.create_model(
        args.model,
        pretrained=True,
        num_classes=len(classes),
        drop_rate=0.2,
    ).to(device)

    criterion = nn.CrossEntropyLoss(weight=weight_tensor, label_smoothing=0.1)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=0.0001)
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=max(1, args.epochs))
    scaler = torch.amp.GradScaler("cuda", enabled=use_amp)

    best_f1 = -1.0
    best_epoch = 0
    best_path = output / "best.pt"
    last_path = output / "last.pt"
    history = []
    started = time.time()

    for epoch in range(1, args.epochs + 1):
        model.train()
        train_loss = 0.0
        train_count = 0

        for images, targets in train_loader:
            images = images.to(device, non_blocking=use_cuda)
            targets = targets.to(device, non_blocking=use_cuda)
            optimizer.zero_grad(set_to_none=True)

            with torch.amp.autocast("cuda", enabled=use_amp):
                logits = model(images)
                loss = criterion(logits, targets)

            if use_amp:
                scaler.scale(loss).backward()
                scaler.step(optimizer)
                scaler.update()
            else:
                loss.backward()
                optimizer.step()

            train_loss += float(loss.item()) * images.size(0)
            train_count += images.size(0)

        scheduler.step()
        train_loss = train_loss / max(1, train_count)

        model.eval()
        val_loss = 0.0
        val_count = 0
        all_targets = []
        all_predictions = []

        with torch.no_grad():
            for images, targets in val_loader:
                images = images.to(device, non_blocking=use_cuda)
                targets = targets.to(device, non_blocking=use_cuda)
                with torch.amp.autocast("cuda", enabled=use_amp):
                    logits = model(images)
                    loss = criterion(logits, targets)

                val_loss += float(loss.item()) * images.size(0)
                val_count += images.size(0)
                predictions = torch.argmax(logits, dim=1)
                all_targets.extend(targets.detach().cpu().tolist())
                all_predictions.extend(predictions.detach().cpu().tolist())

        val_loss = val_loss / max(1, val_count)
        accuracy = float(np.mean(np.array(all_predictions) == np.array(all_targets))) if all_targets else 0.0
        macro_f1 = float(f1_score(all_targets, all_predictions, average="macro", zero_division=0)) if all_targets else 0.0
        lr = float(optimizer.param_groups[0]["lr"])

        record = {
            "epoch": epoch,
            "train_loss": train_loss,
            "val_loss": val_loss,
            "val_accuracy": accuracy,
            "macro_f1": macro_f1,
            "lr": lr,
            "elapsed_sec": time.time() - started,
        }
        history.append(record)
        emit("epoch", **record)

        if macro_f1 > best_f1:
            best_f1 = macro_f1
            best_epoch = epoch
            torch.save(
                {
                    "model": model.state_dict(),
                    "classes": classes,
                    "model_name": args.model,
                    "imgsz": args.imgsz,
                    "macro_f1": macro_f1,
                    "epoch": epoch,
                },
                best_path,
            )
            torch.save(
                {
                    "model": model.state_dict(),
                    "classes": classes,
                    "model_name": args.model,
                    "imgsz": args.imgsz,
                    "macro_f1": macro_f1,
                    "epoch": epoch,
                },
                last_path,
            )
        else:
            torch.save(
                {
                    "model": model.state_dict(),
                    "classes": classes,
                    "model_name": args.model,
                    "imgsz": args.imgsz,
                    "macro_f1": macro_f1,
                    "epoch": epoch,
                },
                last_path,
            )

        if epoch - best_epoch >= args.patience:
            emit("early_stop", epoch=epoch, best_epoch=best_epoch, best_f1=best_f1)
            break

    if not best_path.exists():
        emit("error", message="best checkpoint was not created")
        return 7

    checkpoint = torch.load(best_path, map_location=device, weights_only=False)
    model.load_state_dict(checkpoint["model"])
    model.eval()

    model.eval()
    all_targets = []
    all_predictions = []
    with torch.no_grad():
        for images, targets in val_loader:
            images = images.to(device, non_blocking=use_cuda)
            logits = model(images)
            predictions = torch.argmax(logits, dim=1)
            all_targets.extend(targets.tolist())
            all_predictions.extend(predictions.detach().cpu().tolist())

    report = classification_report(
        all_targets,
        all_predictions,
        target_names=classes,
        output_dict=True,
        zero_division=0,
    )
    matrix = confusion_matrix(all_targets, all_predictions).tolist()
    accuracy = float(np.mean(np.array(all_predictions) == np.array(all_targets))) if all_targets else 0.0
    macro_f1 = float(f1_score(all_targets, all_predictions, average="macro", zero_division=0)) if all_targets else 0.0

    metrics = {
        "accuracy": accuracy,
        "macro_f1": macro_f1,
        "best_epoch": best_epoch,
        "classes": classes,
        "confusion_matrix": matrix,
        "per_class": report,
        "history": history,
    }
    (output / "metrics.json").write_text(json.dumps(metrics, ensure_ascii=False, indent=2), encoding="utf-8")
    (output / "labels.json").write_text(json.dumps(classes, ensure_ascii=False, indent=2), encoding="utf-8")
    emit("trained", best=str(best_path), macro_f1=macro_f1, accuracy=accuracy, best_epoch=best_epoch, metrics=metrics)

    if args.no_export:
        emit("done", best=str(best_path), onnx=None, output=str(output))
        return 0

    emit("phase", phase="exporting", message="Экспорт EfficientNet-B2 в ONNX…")
    try:
        model = model.to("cpu").eval()
        dummy = torch.randn(1, 3, args.imgsz, args.imgsz)
        onnx_path = output / "best.onnx"
        torch.onnx.export(
            model,
            dummy,
            str(onnx_path),
            export_params=True,
            opset_version=17,
            do_constant_folding=True,
            input_names=["images"],
            output_names=["logits"],
            dynamic_axes=None,
        )

        import onnx
        onnx_model = onnx.load(str(onnx_path))
        names_value = "{" + ", ".join(f"{index}: {name!r}" for index, name in enumerate(classes)) + "}"
        onnx_model.metadata_props.append(
            onnx.StringStringEntryProto(key="names", value=names_value)
        )
        onnx_model.metadata_props.append(
            onnx.StringStringEntryProto(key="task", value="classify")
        )
        onnx.save_model(onnx_model, str(onnx_path), save_as_external_data=False)
        for sidecar in output.glob("best.onnx.data*"):
            try:
                sidecar.unlink()
            except Exception:
                pass
        emit("exported", onnx=str(onnx_path), best=str(best_path))
    except Exception as exc:
        emit("error", message="ONNX export failed: " + str(exc), traceback=traceback.format_exc())
        return 8

    emit(
        "done",
        best=str(best_path),
        onnx=str(output / "best.onnx"),
        output=str(output),
        macro_f1=macro_f1,
        accuracy=accuracy,
        best_epoch=best_epoch,
    )
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        emit("error", message="KeyboardInterrupt")
        sys.exit(130)
    except Exception:
        emit("error", message="Unhandled error", traceback=traceback.format_exc())
        sys.exit(1)
""";
}
