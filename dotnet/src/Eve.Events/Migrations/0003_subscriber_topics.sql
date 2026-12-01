-- Until an existing subscription registers its filters, retain its entire unread backlog.
ALTER TABLE subscribers ADD COLUMN exact_topics text[], ADD COLUMN topic_prefixes text[];
