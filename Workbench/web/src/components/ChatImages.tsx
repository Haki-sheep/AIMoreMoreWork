import { useState } from 'react'
import { Image as ImageIcon, LoaderCircle, X } from 'lucide-react'
import type { WorkbenchImageAttachment } from '../../../../Source/Workbench/Contracts/workbench.v1'
import type { DraftImage } from '../store/workbenchStore'
import { Dialog, IconButton } from './ui'

function ImageTile({ image, preview }: { image: WorkbenchImageAttachment; preview: () => void }) {
  return <button type="button" className="chat-image-tile" title={image.fileName} aria-label={`预览图片 ${image.fileName}`} onClick={preview}>
    <img src={image.url} alt={image.fileName} loading="lazy" />
  </button>
}

function ImagePreview({ image, close }: { image?: WorkbenchImageAttachment; close: () => void }) {
  return image && <Dialog className="image-dialog" title={image.fileName} close={close}>
    <img src={image.url} alt={image.fileName} />
  </Dialog>
}

export function MessageImages({ images }: { images: WorkbenchImageAttachment[] }) {
  const [selected, setSelected] = useState<WorkbenchImageAttachment>()
  return <>
    <div className="message-images">{images.map((image) => <ImageTile key={image.attachmentId} image={image} preview={() => setSelected(image)} />)}</div>
    <ImagePreview image={selected} close={() => setSelected(undefined)} />
  </>
}

export function DraftImages({ images, disabled, remove }: { images: DraftImage[]; disabled: boolean; remove: (id: string) => void }) {
  const [selected, setSelected] = useState<WorkbenchImageAttachment>()
  return <>
    <div className="draft-images" aria-label="待发送图片">
      {images.map(({ id, fileName, attachment, error }) => <div className="draft-image" key={id}>
        {attachment ? <ImageTile image={attachment} preview={() => setSelected(attachment)} /> :
          <div className={`draft-placeholder ${error ? 'event-error' : ''}`} title={error || fileName}>
            {error ? <ImageIcon size={16} /> : <LoaderCircle size={16} className="spin" />}
            <span className="truncate">{fileName}</span><span>{error ? '上传失败' : '上传中'}</span>
          </div>}
        <IconButton className="remove-image" disabled={disabled} label={`移除图片 ${fileName}`} onClick={() => remove(id)}><X size={12} /></IconButton>
      </div>)}
    </div>
    <ImagePreview image={selected} close={() => setSelected(undefined)} />
  </>
}
