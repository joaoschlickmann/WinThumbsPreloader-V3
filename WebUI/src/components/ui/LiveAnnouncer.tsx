export interface LiveAnnouncement {
  id: number;
  text: string;
}

export interface LiveAnnouncerProps {
  politeAnnouncement: LiveAnnouncement | null;
  assertiveAnnouncement: LiveAnnouncement | null;
}

export function LiveAnnouncer({
  politeAnnouncement,
  assertiveAnnouncement,
}: LiveAnnouncerProps) {
  return (
    <>
      <div
        role="status"
        aria-live="polite"
        aria-atomic="true"
        className="visually-hidden"
      >
        {politeAnnouncement ? (
          <span key={politeAnnouncement.id}>{politeAnnouncement.text}</span>
        ) : null}
      </div>
      <div
        role="alert"
        aria-live="assertive"
        aria-atomic="true"
        className="visually-hidden"
      >
        {assertiveAnnouncement ? (
          <span key={assertiveAnnouncement.id}>
            {assertiveAnnouncement.text}
          </span>
        ) : null}
      </div>
    </>
  );
}
