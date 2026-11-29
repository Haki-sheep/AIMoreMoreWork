export const imageMimeTypes = ['image/png', 'image/jpeg', 'image/webp', 'image/gif']
export const maxImages = 8
export const maxImageBytes = 10 * 1024 * 1024

export function readImage(file: File) {
  return new Promise<string>((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result).split(',', 2)[1])
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(file)
  })
}
