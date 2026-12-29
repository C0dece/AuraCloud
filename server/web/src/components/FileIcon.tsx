import {
  File,
  FileArchive,
  FileAudio,
  FileCode2,
  FileImage,
  FileText,
  FileVideo,
  Folder,
  HardDrive
} from "lucide-react";
import type { FileCategory } from "../types";

export function FileIcon({ category, size = 18 }: { category: FileCategory; size?: number }) {
  switch (category) {
    case "drive":
      return <HardDrive size={size} className="file-icon folder" strokeWidth={1.75} />;
    case "folder":
      return <Folder size={size} className="file-icon folder" strokeWidth={1.75} />;
    case "image":
      return <FileImage size={size} className="file-icon" strokeWidth={1.65} />;
    case "video":
      return <FileVideo size={size} className="file-icon" strokeWidth={1.65} />;
    case "audio":
      return <FileAudio size={size} className="file-icon" strokeWidth={1.65} />;
    case "pdf":
      return <FileText size={size} className="file-icon" strokeWidth={1.65} />;
    case "text":
      return <FileCode2 size={size} className="file-icon" strokeWidth={1.65} />;
    case "archive":
      return <FileArchive size={size} className="file-icon" strokeWidth={1.65} />;
    default:
      return <File size={size} className="file-icon" strokeWidth={1.65} />;
  }
}
